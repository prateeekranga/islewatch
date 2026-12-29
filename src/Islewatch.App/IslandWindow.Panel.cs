using System.Globalization;
using System.Text;
using Islewatch.Ai;
using Islewatch.App.Windows;
using Islewatch.Core.Ai;
using Islewatch.Core.Events;
using Islewatch.Core.Notes;
using Islewatch.Core.Shelf;
using Islewatch.Core.Tasks;
using Islewatch.Features.Workspace;
using Islewatch.Storage.Repositories;
using Islewatch.Windows.Interop;
using Islewatch.Windows.Media;
using Islewatch.Windows.Notifications;
using Islewatch.Windows.Shell;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;
using Windows.UI;

namespace Islewatch.App;

public sealed partial class IslandWindow
{
    // ==================== PANEL TABS & MEDIA / TASKS / MESSAGES / NOTES / SHELF / AI ====================

    private void PanelTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tab)
        {
            SwitchPanelTab(tab);
        }
    }

    public void SwitchPanelTab(string tab)
    {
        _activePanelTab = tab;
        PanelNowTab.Visibility = tab == "Now" ? Visibility.Visible : Visibility.Collapsed;
        PanelTasksTab.Visibility = tab == "Tasks" ? Visibility.Visible : Visibility.Collapsed;
        PanelMessagesTab.Visibility = tab == "Messages" ? Visibility.Visible : Visibility.Collapsed;
        PanelNotesTab.Visibility = tab == "Notes" ? Visibility.Visible : Visibility.Collapsed;
        PanelShelfTab.Visibility = tab == "Shelf" ? Visibility.Visible : Visibility.Collapsed;
        PanelAiTab.Visibility = tab == "AI" ? Visibility.Visible : Visibility.Collapsed;

        HighlightTab(TabNowBtn, tab == "Now");
        HighlightTab(TabTasksBtn, tab == "Tasks");
        HighlightTab(TabMessagesBtn, tab == "Messages");
        HighlightTab(TabNotesBtn, tab == "Notes");
        HighlightTab(TabShelfBtn, tab == "Shelf");
        HighlightTab(TabAiBtn, tab == "AI");

        if (tab == "Tasks") _tasksRefreshTimer.Start();
        else _tasksRefreshTimer.Stop();

        RefreshActivePanelTab();
    }

    private void HighlightTab(Button btn, bool active)
    {
        btn.Background = active ? new SolidColorBrush(Color.FromArgb(46, 76, 155, 255)) : new SolidColorBrush(Colors.Transparent);
        btn.Foreground = active ? (Brush)Application.Current.Resources["TextPrimaryBrush"] : (Brush)Application.Current.Resources["TextSecondaryBrush"];
    }

    private void RefreshActivePanelTab()
    {
        switch (_activePanelTab)
        {
            case "Now":
                UpdateMediaUi(_services.Media.Current);
                UpdateWatchesUi();
                UpdateTasksAndTimersUi();
                break;
            case "Tasks":
                _ = RefreshTasksResourceRowsAsync();
                UpdateTasksAndTimersUi();
                break;
            case "Messages":
                UpdateMessagesUi();
                break;
            case "Notes":
                _ = RefreshNotesListAsync();
                break;
            case "Shelf":
                _ = RefreshShelfListAsync();
                break;
        }
    }

    private void ClosePanel_Click(object sender, RoutedEventArgs e) => _services.StateMachine.OnEscapePressed(false);
    private void OpenPanelFromPeek_Click(object sender, RoutedEventArgs e) => _services.StateMachine.OpenPanel();
    private void QuickStartWatch_Click(object sender, RoutedEventArgs e) => LaunchWatchThisSelection();
    private void QuickScreenshotTool_Click(object sender, RoutedEventArgs e) => LaunchScreenshotSelection();
    private async void QuickNewNote_Click(object sender, RoutedEventArgs e) => await OpenNewStickyNoteAsync();

    // ==================== MEDIA UI ====================

    private async void UpdateMediaUi(MediaSessionSnapshot? snap)
    {
        UpdateRestingClockAndDots();

        if (snap is null)
        {
            _mediaArtGen++;
            _lastDecodedArtKey = null;
            PeekMediaTitle.Text = "Nothing playing";
            PeekMediaArtist.Text = "Click to open Panel · Alt+Space for Search & AI";
            PeekSeekBar.Visibility = Visibility.Collapsed;
            PeekArtImage.Source = null;
            NowArtImage.Source = null;
            RestingArtImage.Source = null;
            NowMediaTitle.Text = "No active media";
            NowMediaSubtitle.Text = "Play Spotify, Edge, or any media app";
            NowPlayersList.Children.Clear();
            return;
        }

        PeekMediaTitle.Text = snap.Title;
        PeekMediaArtist.Text = string.IsNullOrWhiteSpace(snap.Artist) ? snap.AppName : $"{snap.Artist} · {snap.AppName}";
        PeekPrevBtn.Visibility = snap.CanPrevious ? Visibility.Visible : Visibility.Collapsed;
        PeekNextBtn.Visibility = snap.CanNext ? Visibility.Visible : Visibility.Collapsed;
        PeekPlayPauseBtn.Content = snap.IsPlaying ? "\uE769" : "\uE768";
        NowPlayPauseBtn.Content = snap.IsPlaying ? "\uE769" : "\uE768";

        if (!snap.IsLiveStream && snap.Duration > TimeSpan.Zero)
        {
            PeekSeekBar.Visibility = Visibility.Visible;
            PeekSeekBar.IsEnabled = snap.CanSeek;
            if (!_isUserSeeking)
            {
                _suppressSeekChanged = true;
                PeekSeekBar.Maximum = snap.Duration.TotalSeconds;
                PeekSeekBar.Value = Math.Clamp(snap.Position.TotalSeconds, 0, snap.Duration.TotalSeconds);
                _suppressSeekChanged = false;
            }
        }
        else
        {
            PeekSeekBar.Visibility = Visibility.Collapsed;
        }

        NowMediaTitle.Text = snap.Title;
        NowMediaSubtitle.Text = $"{snap.Artist} · {snap.AppName}";

        // Accent colour checked for 4.5:1 contrast by MediaSessionBridge (MED-4), respects Settings > Look
        var accentBrush = _useDynamicAccent
            ? new SolidColorBrush(Color.FromArgb(255, snap.AccentColor.R, snap.AccentColor.G, snap.AccentColor.B))
            : (Brush)Application.Current.Resources["AccentDefaultBrush"];
        WaveBar1.Background = accentBrush;
        WaveBar2.Background = accentBrush;
        WaveBar3.Background = accentBrush;

        // High #7: Skip redundant BitmapImage decodes on timeline ticks + guard against stale async overwrites
        var artKey = $"{snap.SessionId}|{snap.Title}|{snap.Artist}|{snap.ThumbnailBytes?.Length ?? 0}";
        if (!string.Equals(_lastDecodedArtKey, artKey, StringComparison.Ordinal))
        {
            _lastDecodedArtKey = artKey;
            var gen = ++_mediaArtGen;
            var img = await DecodeImageAsync(snap.ThumbnailBytes);
            if (gen == _mediaArtGen)
            {
                RestingArtImage.Source = img;
                PeekArtImage.Source = img;
                NowArtImage.Source = img;
            }
        }

        // MED-3: Switch players in Panel
        NowPlayersList.Children.Clear();
        foreach (var (sid, name, isCurrent) in _services.Media.ListPlayers())
        {
            var btn = new Button
            {
                Content = isCurrent ? $"● {name}" : name,
                Style = (Style)Application.Current.Resources["PillActionButtonStyle"]
            };
            var capturedSid = sid;
            btn.Click += async (_, _) => await _services.Media.SelectPlayerAsync(capturedSid);
            NowPlayersList.Children.Add(btn);
        }
    }

    private async void MediaPlayPause_Click(object sender, RoutedEventArgs e) => await _services.Media.TogglePlayPauseAsync();
    private async void MediaNext_Click(object sender, RoutedEventArgs e) => await _services.Media.NextAsync();
    private async void MediaPrev_Click(object sender, RoutedEventArgs e) => await _services.Media.PreviousAsync();

    private void PeekSeekBar_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_suppressSeekChanged) return;
        var snap = _services.Media.Current;
        if (snap is null || !snap.CanSeek || snap.IsLiveStream) return;

        _isUserSeeking = true;
        var targetSec = e.NewValue;
        var prev = _seekDebounceCts;
        _seekDebounceCts = null;
        if (prev is not null)
        {
            try { prev.Cancel(); } catch (ObjectDisposedException) { }
            prev.Dispose();
        }
        var cts = new CancellationTokenSource();
        _seekDebounceCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(150, token).ConfigureAwait(false);
                await _services.Media.SeekAsync(TimeSpan.FromSeconds(targetSec)).ConfigureAwait(false);
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (ReferenceEquals(_seekDebounceCts, cts)) _isUserSeeking = false;
                });
            }
            catch (OperationCanceledException) { }
        });
    }

    private async void PeekSeekBar_PointerCaptureLost(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!_isUserSeeking) return;
        _seekDebounceCts?.Cancel();
        _isUserSeeking = false;
        var snap = _services.Media.Current;
        if (snap is { CanSeek: true, IsLiveStream: false })
        {
            await _services.Media.SeekAsync(TimeSpan.FromSeconds(PeekSeekBar.Value));
        }
    }

    // ==================== WATCHES & TIMERS UI ====================

    private void WatchModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (WatchTargetWordBox is null) return;
        var tag = (WatchModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        WatchTargetWordBox.Visibility = tag == "TextAppears" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateWatchesUi()
    {
        UpdateRestingClockAndDots();
        var watches = _services.Watch.ListActiveWatches();

        NowWatchesList.Children.Clear();
        if (watches.Count == 0)
        {
            NowWatchesList.Children.Add(new TextBlock
            {
                Text = "No active watches. Pick a mode above or press the Watch shortcut to draw a box.",
                Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"],
                FontSize = 12
            });
            PeekStatusRow.Text = "No active timers or watches";
            return;
        }

        PeekStatusRow.Text = string.Join(" · ", watches.Select(w =>
        {
            var eta = FormatEta(w.EstimatedTimeLeft);
            return eta is not null ? $"{w.AppName}: {w.StatusLine} ({eta})" : $"{w.AppName}: {w.StatusLine}";
        }));

        foreach (var w in watches)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var etaStr = FormatEta(w.EstimatedTimeLeft);
            var titleLine = etaStr is not null ? $"{w.AppName} — {w.StatusLine} · {etaStr}" : $"{w.AppName} — {w.StatusLine}";
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock { Text = titleLine, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            if (w.ProgressPercent.HasValue)
            {
                stack.Children.Add(new ProgressBar { Minimum = 0, Maximum = 100, Value = w.ProgressPercent.Value, Margin = new Thickness(0, 4, 0, 0) });
            }
            Grid.SetColumn(stack, 0);
            row.Children.Add(stack);

            var stopBtn = new Button { Content = "Stop", Style = (Style)Application.Current.Resources["PillActionButtonStyle"] };
            var id = w.Id;
            stopBtn.Click += (_, _) => _services.Watch.StopWatch(id);
            Grid.SetColumn(stopBtn, 1);
            row.Children.Add(stopBtn);

            NowWatchesList.Children.Add(row);
        }
    }

    private static string? FormatEta(TimeSpan? eta)
    {
        if (eta is null || eta.Value <= TimeSpan.Zero) return null;
        return eta.Value.TotalMinutes >= 1
            ? $"~{(int)eta.Value.TotalMinutes}m {eta.Value.Seconds}s left"
            : $"~{Math.Max(1, (int)Math.Ceiling(eta.Value.TotalSeconds))}s left";
    }

    private async void AddQuickTimer_Click(object sender, RoutedEventArgs e)
    {
        var parsed = TimerParser.TryParse(QuickTimerInput.Text ?? string.Empty);
        if (parsed is null)
        {
            PublishToast("Timer", "Try e.g. '10 min tea' or '25m focus'.");
            return;
        }

        var (ok, msg, _) = await _services.Tasks.CreateTimerAsync(parsed.Duration, parsed.Label);
        if (ok) QuickTimerInput.Text = string.Empty;
        PublishToast("Timer", msg);
    }

    private void ToggleCollectMode_Click(object sender, RoutedEventArgs e)
    {
        if (_services.SmartCopy.IsCollectModeActive) _services.SmartCopy.StopCollectMode();
        else _services.SmartCopy.StartCollectMode();
    }

    private void UpdateCollectModeUi(bool active, int count)
    {
        CollectModeStatusText.Text = active
            ? $"Collecting copies as Source notes ({count} saved). Auto-stops after 30m idle."
            : "Off — turn on to save every copy as a Source note (auto-stops after 30m).";
        CollectModeToggleBtn.Content = active ? $"Stop Collect Mode ({count})" : "Start Collect Mode";
        UpdateRestingClockAndDots();
    }

    private async void UpdateTasksAndTimersUi()
    {
        var timers = await _services.Tasks.ListActiveTimersAsync();
        NowTimersList.Children.Clear();
        foreach (var t in timers)
        {
            var rem = t.EndsAtUtc - DateTimeOffset.UtcNow;
            var remText = rem > TimeSpan.Zero ? $"{(int)rem.TotalMinutes:D2}:{rem.Seconds:D2}" : "Done";
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new TextBlock { Text = $"{t.Label} · {remText}", FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
            var del = new Button { Content = "×", Style = (Style)Application.Current.Resources["PillActionButtonStyle"] };
            var tid = t.Id;
            del.Click += async (_, _) => await _services.Tasks.CancelTimerAsync(tid);
            Grid.SetColumn(del, 1);
            row.Children.Add(del);
            NowTimersList.Children.Add(row);
        }

        var tasks = await _services.Tasks.ListTasksAsync(includeCompleted: false);
        SavedTasksList.Children.Clear();
        if (tasks.Count == 0)
        {
            SavedTasksList.Children.Add(new TextBlock { Text = "No saved tasks yet. Use AI > Brain Dump to Plan.", Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"], FontSize = 12 });
        }
        else
        {
            foreach (var task in tasks)
            {
                var dueStr = task.DueUtc.HasValue
                    ? $" · Due {task.DueUtc.Value.ToLocalTime():MMM d HH:mm}{(task.DueGuessed ? " (guessed)" : "")}"
                    : string.Empty;
                var cb = new CheckBox { Content = $"{task.Title}{dueStr}", FontSize = 12 };
                var captured = task;
                cb.Checked += async (_, _) => await _services.Tasks.SaveTaskAsync(captured with { DoneUtc = DateTimeOffset.UtcNow });
                SavedTasksList.Children.Add(cb);
            }
        }
    }

    private async Task RefreshTasksResourceRowsAsync()
    {
        // RUN-4 & Fix #5: Offload process/window enumeration off the UI thread (0ms UI stall!)
        var ownHwnd = _interop.Handle;
        var ((topCpu, topMem), windows) = await Task.Run(() =>
            (_services.Tasks.SampleTopProcesses(), _services.Tasks.ListOpenWindows(ownHwnd))).ConfigureAwait(false);

        DispatcherQueue.TryEnqueue(() =>
        {
            TopCpuList.Children.Clear();
            foreach (var p in topCpu)
            {
                TopCpuList.Children.Add(new TextBlock { Text = $"{p.ProcessName}: {p.CpuPercent:0.0}%", FontSize = 11 });
            }

            TopMemList.Children.Clear();
            foreach (var p in topMem)
            {
                TopMemList.Children.Add(new TextBlock { Text = $"{p.ProcessName}: {p.MemoryMb:0} MB", FontSize = 11 });
            }

            // RUN-1 & RUN-5: Open Alt+Tab windows + two-click End App
            OpenWindowsList.Children.Clear();
            foreach (var w in windows.Take(12))
            {
                var row = new Grid { ColumnSpacing = 6 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var labelBtn = new Button
                {
                    Content = $"{w.ProcessName} — {w.Title}",
                    Background = new SolidColorBrush(Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    FontSize = 12
                };
                var hwnd = w.Handle;
                labelBtn.Click += (_, _) =>
                {
                    _services.Tasks.SwitchToWindow(hwnd);
                    _services.StateMachine.OnEscapePressed(false);
                };
                row.Children.Add(labelBtn);

                var closeBtn = new Button { Content = "Close", Style = (Style)Application.Current.Resources["PillActionButtonStyle"] };
                closeBtn.Click += (_, _) => _services.Tasks.CloseWindow(hwnd);
                Grid.SetColumn(closeBtn, 1);
                row.Children.Add(closeBtn);

                var endBtn = new Button
                {
                    Content = _pendingKillPid == w.ProcessId ? "Confirm End" : "End app",
                    Style = (Style)Application.Current.Resources["PillActionButtonStyle"]
                };
                var pid = w.ProcessId;
                endBtn.Click += (_, _) =>
                {
                    if (_pendingKillPid == pid)
                    {
                        _services.Tasks.EndApp(pid);
                        _pendingKillPid = 0;
                        _ = RefreshTasksResourceRowsAsync();
                    }
                    else
                    {
                        _pendingKillPid = pid;
                        endBtn.Content = "Confirm End";
                    }
                };
                Grid.SetColumn(endBtn, 2);
                row.Children.Add(endBtn);

                OpenWindowsList.Children.Add(row);
            }
        });
    }

    private async void ExportTasksMarkdown_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var tasks = await _services.Tasks.ListTasksAsync(includeCompleted: true);
            var sb = new StringBuilder("# Islewatch Tasks\n\n");
            foreach (var t in tasks)
            {
                var box = t.DoneUtc.HasValue ? "[x]" : "[ ]";
                var due = t.DueUtc.HasValue ? $" (due {t.DueUtc.Value.ToLocalTime():yyyy-MM-dd HH:mm})" : "";
                sb.AppendLine($"- {box} {t.Title}{due}");
            }
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), $"islewatch-tasks-{DateTime.Now:yyyyMMdd}.md");
            await File.WriteAllTextAsync(path, sb.ToString(), Encoding.UTF8);
            WindowsShellHelper.RevealInExplorer(path);
        }
        catch (Exception ex)
        {
            _services.Logger.Error("Tasks", "export_failed", ex);
            PublishToast("Tasks", "Could not export tasks Markdown file.");
        }
    }

    // ==================== MESSAGES UI ====================

    private void UpdateMessagesUi()
    {
        var access = _services.Messages.AccessState;
        MessagesAccessBanner.Text = access switch
        {
            NotificationAccessState.Allowed => "Notification access active",
            NotificationAccessState.Denied => "Notification access denied — enable in Windows Privacy Settings",
            NotificationAccessState.Unsupported => "Packaged MSIX build needed for Windows notifications",
            _ => "Notification access not granted yet"
        };
        GrantNotificationsBtn.Visibility = access != NotificationAccessState.Allowed ? Visibility.Visible : Visibility.Collapsed;
        HideMessageTextBtn.Content = _services.Messages.HideMessageText ? "Hide message text: On" : "Hide message text: Off";

        var items = _services.Messages.GetActiveMessages();
        MessagesListPanel.Children.Clear();
        if (items.Count == 0)
        {
            MessagesListPanel.Children.Add(new TextBlock { Text = "No notifications in Windows Notification Centre.", Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"], FontSize = 12 });
            return;
        }

        foreach (var m in items)
        {
            var card = new Border { Background = (Brush)Application.Current.Resources["SurfaceCardBrush"], CornerRadius = new CornerRadius(10), Padding = new Thickness(10) };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var stack = new StackPanel { Spacing = 2 };
            stack.Children.Add(new TextBlock { Text = $"{m.AppName} · {(_services.Messages.HideMessageText ? "Hidden" : m.Title)}", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            if (!_services.Messages.HideMessageText && !string.IsNullOrWhiteSpace(m.Body))
            {
                stack.Children.Add(new TextBlock { Text = m.Body, FontSize = 11, Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"], MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis });
            }
            grid.Children.Add(stack);

            var msgActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            if (!string.IsNullOrWhiteSpace(m.AppId))
            {
                var openBtn = new Button { Content = "Open", Style = (Style)Application.Current.Resources["PillActionButtonStyle"] };
                var appId = m.AppId;
                openBtn.Click += (_, _) => WindowsShellHelper.LaunchAppByAumidOrPath(appId);
                msgActions.Children.Add(openBtn);
            }
            var dismiss = new Button { Content = "Dismiss", Style = (Style)Application.Current.Resources["PillActionButtonStyle"] };
            var id = m.NotificationId;
            dismiss.Click += (_, _) => _services.Messages.DismissMessage(id);
            msgActions.Children.Add(dismiss);
            Grid.SetColumn(msgActions, 1);
            grid.Children.Add(msgActions);

            card.Child = grid;
            MessagesListPanel.Children.Add(card);
        }
    }

    private async void GrantNotifications_Click(object sender, RoutedEventArgs e)
    {
        var result = await _services.Messages.RequestAccessAsync();
        if (result != NotificationAccessState.Allowed)
        {
            WindowsShellHelper.OpenMsSettingsUri("ms-settings:privacy-notifications");
        }
        UpdateMessagesUi();
    }

    private async void ToggleHideMessageText_Click(object sender, RoutedEventArgs e)
    {
        _services.Messages.HideMessageText = !_services.Messages.HideMessageText;
        await _services.Settings.SetAsync("messages.hide_text", _services.Messages.HideMessageText.ToString());
        UpdateMessagesUi();
    }

    private async void RefreshMessages_Click(object sender, RoutedEventArgs e) => await _services.Messages.RefreshFromWindowsAsync();

    // ==================== STICKY NOTES UI (NOTE-1..NOTE-11, DEV-1..DEV-5, RES-1..RES-4) ====================

    public async Task OpenNewStickyNoteAsync()
    {
        var note = await _services.Notes.CreateNoteAsync(NoteType.Text, "", "");
        _services.StateMachine.OpenPanel(allowFromHidden: true);
        _services.StateMachine.OnPanelBodyClicked();
        _interop.AllowPanelFocus();
        Activate();
        SwitchPanelTab("Notes");
        LoadNoteIntoEditor(note);
        NoteBodyBox.Focus(FocusState.Programmatic);
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            NoteBodyBox.Focus(FocusState.Programmatic);
        });
    }

    public async Task SaveCurrentSelectionAsSourceNoteAsync()
    {
        var sel = await SelectionAndPasteInterop.CaptureSelectionAsync(_interop.Handle, _clipboardReader);
        if (sel is null)
        {
            PublishToast("Notes", "Select text first, then press Alt+Shift+C.");
            return;
        }

        var firstLine = sel.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "Saved quote";
        var title = firstLine.Length > 60 ? firstLine[..60] + "…" : firstLine;
        var note = await _services.Notes.CreateNoteAsync(
            type: NoteType.Source,
            title: title,
            body: sel.Text,
            sourceTitle: sel.SourceWindowTitle,
            sourceUrl: sel.SourceUrl, // RES-2: blank if unknown, never guessed!
            tags: ["source"]);

        PublishToast("Source Note Saved", string.IsNullOrWhiteSpace(sel.SourceUrl)
            ? "Saved quote (no link found — add it in Notes)."
            : $"Saved quote with source from {sel.SourceProcessName}.");

        if (string.IsNullOrWhiteSpace(sel.SourceUrl))
        {
            LoadNoteIntoEditor(note);
        }
    }

    private async Task RefreshNotesListAsync()
    {
        _notesSearchCts?.Cancel();
        var myCts = new CancellationTokenSource();
        _notesSearchCts = myCts;
        var ct = myCts.Token;

        var query = NotesSearchBox.Text?.Trim() ?? string.Empty;
        string? tagFilter = null;
        if (query.StartsWith('#') && !query.Contains(' '))
        {
            tagFilter = query[1..];
            query = string.Empty;
        }

        IReadOnlyList<NoteRecord> notes;
        try
        {
            notes = await _services.Notes.SearchAsync(query, type: _noteFilterType, tag: tagFilter, ct: ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // High #9: discard stale out-of-order search results
        if (!ReferenceEquals(_notesSearchCts, myCts) || ct.IsCancellationRequested) return;

        NotesListPanel.Children.Clear();

        foreach (var note in notes)
        {
            var isSelected = _selectedNote?.Id == note.Id;
            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(8, 6, 8, 6),
                CornerRadius = new CornerRadius(8),
                Background = isSelected ? new SolidColorBrush(Color.FromArgb(48, 76, 155, 255)) : new SolidColorBrush(Color.FromArgb(16, 255, 255, 255)),
                BorderThickness = new Thickness(0),
                CanDrag = true // FILE-11: drag note out to get text OR .md file in a folder!
            };
            var captured = note;
            btn.DragStarting += async (_, dragArgs) =>
            {
                _isInternalDragActive = true;
                var deferral = dragArgs.GetDeferral();
                try
                {
                    dragArgs.AllowedOperations = DataPackageOperation.Copy;
                    dragArgs.Data.RequestedOperation = DataPackageOperation.Copy;
                    dragArgs.Data.SetText(string.IsNullOrWhiteSpace(captured.Body) ? captured.Title : captured.Body);
                    Directory.CreateDirectory(_services.Database.TempExportsDirectory);
                    var exportedPath = await MarkdownNoteExporter.ExportNoteToDirectoryAsync(captured, _services.Database.TempExportsDirectory);
                    var sf = await StorageFile.GetFileFromPathAsync(exportedPath);
                    dragArgs.Data.SetStorageItems([sf], readOnly: true);
                }
                catch
                {
                    _isInternalDragActive = false;
                }
                finally
                {
                    deferral.Complete();
                }
            };
            btn.DropCompleted += InternalDrag_DropCompleted;
            var stack = new StackPanel { Spacing = 1 };
            stack.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(note.Title) ? "Untitled note" : note.Title,
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            var meta = $"{note.Type} · {note.UpdatedUtc.ToLocalTime():MMM d HH:mm}";
            if (note.RemindUtc.HasValue) meta += " · ⏰";
            if (!string.IsNullOrWhiteSpace(note.AttachApp) || !string.IsNullOrWhiteSpace(note.AttachTitleContains)) meta += " · 📎";
            stack.Children.Add(new TextBlock
            {
                Text = meta,
                FontSize = 10,
                Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"]
            });
            btn.Content = stack;
            btn.Click += (_, _) => LoadNoteIntoEditor(captured);
            NotesListPanel.Children.Add(btn);
        }

        if (_selectedNote is null && notes.Count > 0)
        {
            LoadNoteIntoEditor(notes[0]);
        }
    }

    private void NoteTypeFilter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string tag)
        {
            _noteFilterType = tag switch
            {
                "Text" => NoteType.Text,
                "Checklist" => NoteType.Checklist,
                "Code" => NoteType.Code,
                "Source" => NoteType.Source,
                _ => null
            };
            _ = RefreshNotesListAsync();
        }
    }

    private void FlushPendingNoteEdit()
    {
        if (!_noteDirty || _selectedNote is null) return;
        _noteAutosaveCts?.Cancel();
        var tags = (NoteTagsBox.Text ?? string.Empty)
            .Split([',', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim().TrimStart('#'))
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var toSave = _selectedNote with
        {
            Title = NoteTitleBox.Text ?? string.Empty,
            Body = NoteBodyBox.Text ?? string.Empty,
            SourceUrl = string.IsNullOrWhiteSpace(NoteSourceUrlBox.Text) ? null : NoteSourceUrlBox.Text.Trim(),
            Thoughts = string.IsNullOrWhiteSpace(NoteThoughtsBox.Text) ? null : NoteThoughtsBox.Text,
            Tags = tags
        };
        _selectedNote = toSave;
        _noteDirty = false;
        _ = PersistNoteAsync(toSave);
    }

    private void LoadNoteIntoEditor(NoteRecord note)
    {
        // High #9: flush unsaved edits on previous note before switching!
        if (_selectedNote is not null && _selectedNote.Id != note.Id)
        {
            FlushPendingNoteEdit();
        }

        _suppressNoteChangeEvents = true;
        _selectedNote = note;
        _noteDirty = false;
        NoteTitleBox.Text = note.Title;
        NoteBodyBox.Text = note.Body;
        NoteTagsBox.Text = string.Join(", ", note.Tags.Select(t => $"#{t}"));
        NoteSourceUrlBox.Text = note.SourceUrl ?? string.Empty;
        NoteThoughtsBox.Text = note.Thoughts ?? string.Empty;
        NoteSourceBar.Visibility = note.Type == NoteType.Source ? Visibility.Visible : Visibility.Collapsed;
        NoteThoughtsBox.Visibility = note.Type == NoteType.Source ? Visibility.Visible : Visibility.Collapsed;
        NoteLanguageCombo.Visibility = note.Type == NoteType.Code ? Visibility.Visible : Visibility.Collapsed;
        SelectNoteLanguage(note.Language);
        ApplyNoteStyleToEditor(note);

        NoteTypeCombo.SelectedIndex = note.Type switch
        {
            NoteType.Checklist => 1,
            NoteType.Code => 2,
            NoteType.Source => 3,
            _ => 0
        };

        UpdateSecretWarningBanner(note.Body);
        UpdateLargePasteBanner(note.Body);
        UpdateNoteStatusIndicator(note, "Saved");
        _suppressNoteChangeEvents = false;
    }

    private void ApplyNoteStyleToEditor(NoteRecord note)
    {
        NoteBodyBox.FontSize = Math.Clamp(note.Style.FontSize, 10, 24);
        NoteBodyBox.FontFamily = note.Type == NoteType.Code
            ? new FontFamily("Cascadia Code, Consolas")
            : new FontFamily(string.IsNullOrWhiteSpace(note.Style.FontFamily) ? "Segoe UI Variable" : note.Style.FontFamily);

        if (TryParseHexColor(note.Style.ColorHex, out var c))
        {
            NoteEditorCard.Background = new SolidColorBrush(Color.FromArgb((byte)Math.Round(Math.Clamp(note.Style.Opacity, 0.5, 1.0) * 235), c.R, c.G, c.B));
        }
        else
        {
            NoteEditorCard.Background = (Brush)Application.Current.Resources["SurfaceCardBrush"];
        }

        if (_pinnedNoteWindows.TryGetValue(note.Id, out var pinned))
        {
            pinned.ApplyUpdatedNote(note);
        }
    }

    private void SelectNoteLanguage(string? language)
    {
        var target = string.IsNullOrWhiteSpace(language) ? "plain" : language.ToLowerInvariant();
        for (int i = 0; i < NoteLanguageCombo.Items.Count; i++)
        {
            if (NoteLanguageCombo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Content?.ToString(), target, StringComparison.OrdinalIgnoreCase))
            {
                NoteLanguageCombo.SelectedIndex = i;
                return;
            }
        }
        NoteLanguageCombo.SelectedIndex = NoteLanguageCombo.Items.Count - 1;
    }

    private void NoteLanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressNoteChangeEvents || _selectedNote is null) return;
        if (NoteLanguageCombo.SelectedItem is ComboBoxItem item)
        {
            _selectedNote = _selectedNote with { Language = item.Content?.ToString() };
            ScheduleNoteAutosave();
        }
    }

    private void NoteEditor_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressNoteChangeEvents || _selectedNote is null) return;

        // DEV-1: Detect pasted code automatically
        if (_selectedNote.Type == NoteType.Text)
        {
            var (isCode, lang) = CodeLanguageDetector.Detect(NoteBodyBox.Text);
            if (isCode)
            {
                _selectedNote = _selectedNote with { Type = NoteType.Code, Language = lang };
                _suppressNoteChangeEvents = true;
                NoteTypeCombo.SelectedIndex = 2;
                NoteLanguageCombo.Visibility = Visibility.Visible;
                SelectNoteLanguage(lang);
                ApplyNoteStyleToEditor(_selectedNote);
                _suppressNoteChangeEvents = false;
            }
        }

        UpdateSecretWarningBanner(NoteBodyBox.Text);
        UpdateLargePasteBanner(NoteBodyBox.Text);
        ScheduleNoteAutosave();
    }

    private void UpdateLargePasteBanner(string? body)
    {
        bool tooLarge = body is not null && Encoding.UTF8.GetByteCount(body) > NotesService.MaxInlinePasteBytes;
        NoteLargePasteBanner.Visibility = tooLarge ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void SaveLargePasteToShelf_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedNote is null || string.IsNullOrEmpty(NoteBodyBox.Text)) return;
        var bytes = Encoding.UTF8.GetBytes(NoteBodyBox.Text);
        var name = string.IsNullOrWhiteSpace(_selectedNote.Title) ? "large-note.txt" : $"{_selectedNote.Title}.txt";
        await _services.Shelf.HoldVirtualBytesAsync(name, bytes);
        NoteBodyBox.Text = NoteBodyBox.Text[..Math.Min(2000, NoteBodyBox.Text.Length)] + "\n\n[Full >1 MB text saved as a file on File Shelf]";
        NoteLargePasteBanner.Visibility = Visibility.Collapsed;
        PublishToast("File Shelf", $"Saved {name} to File Shelf.");
    }

    private void UpdateNoteStatusIndicator(NoteRecord note, string saveLabel)
    {
        if (note.Type == NoteType.Checklist)
        {
            var (done, total) = CountChecklistProgress(NoteBodyBox.Text ?? string.Empty);
            NoteSaveStatusText.Text = total > 0 ? $"{done}/{total} done · {saveLabel}" : saveLabel;
        }
        else
        {
            NoteSaveStatusText.Text = saveLabel;
        }
    }

    private static (int Done, int Total) CountChecklistProgress(string text)
    {
        int done = 0, total = 0;
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimStart();
            if (line.StartsWith("- [x]", StringComparison.OrdinalIgnoreCase) || line.StartsWith("* [x]", StringComparison.OrdinalIgnoreCase))
            {
                done++;
                total++;
            }
            else if (line.StartsWith("- [ ]", StringComparison.Ordinal) || line.StartsWith("* [ ]", StringComparison.Ordinal))
            {
                total++;
            }
        }
        return (done, total);
    }

    private void NoteTypeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressNoteChangeEvents || _selectedNote is null) return;
        var nextType = NoteTypeCombo.SelectedIndex switch
        {
            1 => NoteType.Checklist,
            2 => NoteType.Code,
            3 => NoteType.Source,
            _ => NoteType.Text
        };
        _selectedNote = _selectedNote with { Type = nextType };
        NoteSourceBar.Visibility = nextType == NoteType.Source ? Visibility.Visible : Visibility.Collapsed;
        NoteThoughtsBox.Visibility = nextType == NoteType.Source ? Visibility.Visible : Visibility.Collapsed;
        NoteLanguageCombo.Visibility = nextType == NoteType.Code ? Visibility.Visible : Visibility.Collapsed;
        ApplyNoteStyleToEditor(_selectedNote);
        ScheduleNoteAutosave();
    }

    private void NoteStyle_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedNote is null || sender is not FrameworkElement anchor) return;
        var panel = new StackPanel { Spacing = 8, Width = 260 };
        panel.Children.Add(new TextBlock { Text = "Note colour (NOTE-5)", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });

        var swatchRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        foreach (var (name, hex) in NoteStyle.Palette)
        {
            var swatchBtn = new Button
            {
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(12),
                Background = TryParseHexColor(hex, out var sc) ? new SolidColorBrush(sc) : new SolidColorBrush(Colors.Black),
                BorderBrush = new SolidColorBrush(Colors.White),
                BorderThickness = new Thickness(1)
            };
            ToolTipService.SetToolTip(swatchBtn, name);
            var capturedHex = hex;
            swatchBtn.Click += (_, _) => UpdateSelectedNoteStyle(s => s with { ColorHex = capturedHex });
            swatchRow.Children.Add(swatchBtn);
        }
        panel.Children.Add(swatchRow);

        var customHexBox = new TextBox { Header = "Custom hex", PlaceholderText = "#1E1E24", Text = _selectedNote.Style.ColorHex };
        var applyHexBtn = new Button { Content = "Apply colour", Style = (Style)Application.Current.Resources["PillActionButtonStyle"] };
        applyHexBtn.Click += (_, _) =>
        {
            if (TryParseHexColor(customHexBox.Text, out _))
            {
                UpdateSelectedNoteStyle(s => s with { ColorHex = customHexBox.Text.Trim() });
            }
        };
        panel.Children.Add(customHexBox);
        panel.Children.Add(applyHexBtn);

        var fontCombo = new ComboBox { Header = "Font", Width = 240 };
        string[] fonts = ["Segoe UI Variable", "Cascadia Code", "Georgia", "Consolas"];
        foreach (var f in fonts) fontCombo.Items.Add(f);
        fontCombo.SelectedItem = fonts.Contains(_selectedNote.Style.FontFamily) ? _selectedNote.Style.FontFamily : fonts[0];
        fontCombo.SelectionChanged += (_, _) =>
        {
            if (fontCombo.SelectedItem is string f) UpdateSelectedNoteStyle(s => s with { FontFamily = f });
        };
        panel.Children.Add(fontCombo);

        var sizeSlider = new Slider { Header = "Text size", Minimum = 11, Maximum = 22, Value = _selectedNote.Style.FontSize };
        sizeSlider.ValueChanged += (_, args) => UpdateSelectedNoteStyle(s => s with { FontSize = args.NewValue });
        panel.Children.Add(sizeSlider);

        var opacitySlider = new Slider { Header = "See-through opacity", Minimum = 0.5, Maximum = 1.0, StepFrequency = 0.05, Value = _selectedNote.Style.Opacity };
        opacitySlider.ValueChanged += (_, args) => UpdateSelectedNoteStyle(s => s with { Opacity = args.NewValue });
        panel.Children.Add(opacitySlider);

        var flyout = new Flyout { Content = panel };
        flyout.ShowAt(anchor);
    }

    private void UpdateSelectedNoteStyle(Func<NoteStyle, NoteStyle> transform)
    {
        if (_selectedNote is null) return;
        _selectedNote = _selectedNote with { Style = transform(_selectedNote.Style) };
        ApplyNoteStyleToEditor(_selectedNote);
        ScheduleNoteAutosave();
    }

    private void NoteRemind_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedNote is null || sender is not FrameworkElement anchor) return;
        var flyout = new MenuFlyout();
        void AddOption(string label, DateTimeOffset? whenUtc)
        {
            var item = new MenuFlyoutItem { Text = label };
            item.Click += async (_, _) =>
            {
                if (_selectedNote is null) return;
                _selectedNote = _selectedNote with { RemindUtc = whenUtc };
                await _services.Notes.SaveNoteAsync(_selectedNote);
                PublishToast("Note Reminder", whenUtc.HasValue ? $"Reminder set for {whenUtc.Value.ToLocalTime():g}" : "Reminder cleared.");
            };
            flyout.Items.Add(item);
        }

        AddOption("In 15 minutes", DateTimeOffset.UtcNow.AddMinutes(15));
        AddOption("In 1 hour", DateTimeOffset.UtcNow.AddHours(1));
        var tomorrow9 = new DateTimeOffset(DateTime.Today.AddDays(1).AddHours(9), DateTimeOffset.Now.Offset).ToUniversalTime();
        AddOption("Tomorrow at 9:00 AM", tomorrow9);
        if (_selectedNote.RemindUtc.HasValue)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            AddOption($"Clear reminder ({_selectedNote.RemindUtc.Value.ToLocalTime():g})", null);
        }
        flyout.ShowAt(anchor);
    }

    private void NoteAttach_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedNote is null || sender is not FrameworkElement anchor) return;
        var panel = new StackPanel { Spacing = 8, Width = 260 };
        panel.Children.Add(new TextBlock { Text = "Attach note to window (DEV-2)", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        var appBox = new TextBox { Header = "Process / app name (optional)", PlaceholderText = "e.g. Code", Text = _selectedNote.AttachApp ?? string.Empty };
        var titleBox = new TextBox { Header = "Window title contains (optional)", PlaceholderText = "e.g. shop-backend", Text = _selectedNote.AttachTitleContains ?? string.Empty };
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var saveBtn = new Button { Content = "Save attachment", Style = (Style)Application.Current.Resources["PillActionButtonStyle"] };
        var clearBtn = new Button { Content = "Clear", Style = (Style)Application.Current.Resources["PillActionButtonStyle"] };
        var flyout = new Flyout { Content = panel };

        saveBtn.Click += async (_, _) =>
        {
            if (_selectedNote is null) return;
            _selectedNote = _selectedNote with
            {
                AttachApp = string.IsNullOrWhiteSpace(appBox.Text) ? null : appBox.Text.Trim(),
                AttachTitleContains = string.IsNullOrWhiteSpace(titleBox.Text) ? null : titleBox.Text.Trim()
            };
            await _services.Notes.SaveNoteAsync(_selectedNote);
            flyout.Hide();
            PublishToast("Attached Note", "Note will appear automatically when matching window is active.");
        };
        clearBtn.Click += async (_, _) =>
        {
            if (_selectedNote is null) return;
            _selectedNote = _selectedNote with { AttachApp = null, AttachTitleContains = null };
            await _services.Notes.SaveNoteAsync(_selectedNote);
            flyout.Hide();
            PublishToast("Attached Note", "Attachment cleared.");
        };

        btnRow.Children.Add(saveBtn);
        btnRow.Children.Add(clearBtn);
        panel.Children.Add(appBox);
        panel.Children.Add(titleBox);
        panel.Children.Add(btnRow);
        flyout.ShowAt(anchor);
    }

    private static bool TryParseHexColor(string? hex, out Color color)
    {
        color = Color.FromArgb(255, 30, 30, 36);
        if (string.IsNullOrWhiteSpace(hex)) return false;
        var h = hex.Trim().TrimStart('#');
        if (h.Length == 6 &&
            byte.TryParse(h[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r) &&
            byte.TryParse(h[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g) &&
            byte.TryParse(h[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
        {
            color = Color.FromArgb(255, r, g, b);
            return true;
        }
        return false;
    }

    private void ScheduleNoteAutosave()
    {
        _noteDirty = true;
        NoteSaveStatusText.Text = "Saving…";
        _noteAutosaveCts?.Cancel();
        var cts = new CancellationTokenSource();
        _noteAutosaveCts = cts;
        var ct = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(450, ct).ConfigureAwait(false); // NOTE-2: saves automatically within 1s
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (ct.IsCancellationRequested || _selectedNote is null) return;
                    FlushPendingNoteEdit();
                });
            }
            catch (OperationCanceledException) { }
        }, ct);
    }

    private async Task PersistNoteAsync(NoteRecord note)
    {
        await _services.Notes.SaveNoteAsync(note);
        DispatcherQueue.TryEnqueue(() => UpdateNoteStatusIndicator(note, "Saved"));
    }

    private void UpdateSecretWarningBanner(string? text)
    {
        var warning = SecretDetector.Inspect(text);
        NoteSecretWarningBanner.Visibility = warning is not null ? Visibility.Visible : Visibility.Collapsed;
        NoteSecretWarningText.Text = warning?.Message ?? string.Empty;
    }

    private void NotesSearchBox_TextChanged(object sender, TextChangedEventArgs e) => _ = RefreshNotesListAsync();
    private async void NotesNew_Click(object sender, RoutedEventArgs e) => await OpenNewStickyNoteAsync();

    private async void NotesTemplates_Click(object sender, RoutedEventArgs e)
    {
        var templates = await _services.Notes.ListTemplatesAsync();
        var flyout = new MenuFlyout();
        foreach (var tmpl in templates)
        {
            var item = new MenuFlyoutItem { Text = tmpl.Title };
            var captured = tmpl;
            item.Click += async (_, _) =>
            {
                var created = await _services.Notes.CreateFromTemplateAsync(captured);
                LoadNoteIntoEditor(created);
            };
            flyout.Items.Add(item);
        }
        if (sender is FrameworkElement fe) flyout.ShowAt(fe);
    }

    private async void NotesExportAll_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var exportDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), $"IslewatchNotes-{DateTime.Now:yyyyMMdd}");
            int count = await _services.Notes.ExportAllNotesAsync(exportDir);
            PublishToast("Notes Exported", $"Exported {count} notes to {exportDir}");
            WindowsShellHelper.OpenFileOrFolder(exportDir);
        }
        catch (Exception ex)
        {
            _services.Logger.Error("Notes", "export_failed", ex);
            PublishToast("Notes", "Could not export notes.");
        }
    }

    private async void PinSelectedNote_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedNote is null) return;
        var mon = MonitorService.ResolveTargetMonitor(_monitorMode, _fixedMonitorName);
        int wPx = (int)Math.Round(300 * mon.DpiScale);
        int hPx = (int)Math.Round(260 * mon.DpiScale);
        var pin = new NotePinRecord(_selectedNote.Id, mon.DeviceName, mon.WorkLeftPx + 80, mon.WorkTopPx + 100, wPx, hPx, true, false);
        await _services.Notes.SavePinAsync(pin);
        OpenPinnedNoteWindow(_selectedNote, pin);
    }

    private void OpenPinnedNoteWindow(NoteRecord note, NotePinRecord pin, bool persistPin = true)
    {
        if (_pinnedNoteWindows.TryGetValue(note.Id, out var existing))
        {
            existing.Activate();
            return;
        }

        var win = new PinnedNoteWindow(_services, note, pin, persistPin);
        win.Closed += (_, _) => _pinnedNoteWindows.Remove(note.Id);
        _pinnedNoteWindows[note.Id] = win;
        win.Activate();
    }

    private void ToggleAllPinnedNotesVisibility()
    {
        // NOTE-9: One shortcut hides or shows all pinned notes for screen sharing
        _pinnedNotesVisible = !_pinnedNotesVisible;
        foreach (var win in _pinnedNoteWindows.Values)
        {
            win.SetVisibilityForScreenShare(_pinnedNotesVisible);
        }
        PublishToast("Pinned Notes", _pinnedNotesVisible ? "Pinned notes shown." : "Pinned notes hidden for screen sharing.");
    }

    private void CopySelectedNote_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedNote is null) return;
        ClipboardPrivacyReader.TrySetUnicodeText(_interop.Handle, NoteBodyBox.Text ?? string.Empty);
        PublishToast("Notes", "Copied note with exact spacing.");
    }

    private async void DeleteSelectedNote_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedNote is null) return;
        _noteAutosaveCts?.Cancel();
        _noteDirty = false;
        var idToDelete = _selectedNote.Id;
        _lastDeletedNoteId = idToDelete;
        _selectedNote = null;
        _suppressNoteChangeEvents = true;
        NoteTitleBox.Text = string.Empty;
        NoteBodyBox.Text = string.Empty;
        _suppressNoteChangeEvents = false;

        await _services.Notes.SoftDeleteAsync(idToDelete);
        _services.Publish(new IslandEvent(
            Id: $"note_deleted:{_lastDeletedNoteId}",
            Source: "Note moved to bin (30 days)",
            Priority: EventPriority.UserRequestedResult,
            ShowFor: TimeSpan.FromSeconds(5),
            Payload: "Click Undo to restore immediately.",
            At: DateTimeOffset.UtcNow));
    }

    private void OpenNoteSource_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(NoteSourceUrlBox.Text))
        {
            WindowsShellHelper.OpenSafeUrl(NoteSourceUrlBox.Text);
        }
    }

    private async void SaveNoteAsTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedNote is null) return;
        await _services.Notes.SaveAsTemplateAsync(_selectedNote);
        PublishToast("Templates", $"Saved '{_selectedNote.Title}' as a template.");
    }

    private void AskAiAboutNote_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedNote is null) return;
        _capturedSelection = null;
        _attachedFilePath = null;
        _attachedCustomLabel = $"Note: {(string.IsNullOrWhiteSpace(_selectedNote.Title) ? "Untitled" : _selectedNote.Title)}";
        _attachedCustomText = NoteBodyBox.Text;
        OpenCommandPalette();
    }

    // ==================== FILE SHELF UI (FILE-1..FILE-11) ====================

    private async Task RefreshShelfListAsync()
    {
        var items = await _services.Shelf.ListItemsAsync();
        // High #7: Offload File.Exists / Directory.Exists (which can stall on network shares) off the UI thread!
        var itemsWithStatus = await Task.Run(() => items.Select(i => (Item: i, Missing: i.IsMissingOnDisk)).ToList());
        ShelfItemsPanel.Children.Clear();

        if (itemsWithStatus.Count == 0)
        {
            ShelfItemsPanel.Children.Add(new TextBlock
            {
                Text = "Shelf is empty. Drag files, images, links, or text onto the notch at the top of your screen.",
                Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"],
                FontSize = 12
            });
            return;
        }

        foreach (var (item, missing) in itemsWithStatus)
        {
            var card = new Border
            {
                Background = (Brush)Application.Current.Resources["SurfaceCardBrush"],
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10, 8, 10, 8),
                CanDrag = !missing
            };

            // FILE-2 & FILE-4: Drag out with StorageItems; Copy by default, Move only when Shift is held!
            var captured = item;
            card.DragStarting += async (_, args) =>
            {
                _isInternalDragActive = true;
                var deferral = args.GetDeferral();
                try
                {
                    bool shiftDown = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                        .HasFlag(global::Windows.UI.Core.CoreVirtualKeyStates.Down);
                    var mode = ShelfRules.ResolveDragTransferMode(shiftDown);
                    args.AllowedOperations = mode == DragTransferMode.Move
                        ? DataPackageOperation.Copy | DataPackageOperation.Move
                        : DataPackageOperation.Copy;
                    args.Data.RequestedOperation = mode == DragTransferMode.Move
                        ? DataPackageOperation.Move
                        : DataPackageOperation.Copy;

                    if (!string.IsNullOrWhiteSpace(captured.Path) && File.Exists(captured.Path))
                    {
                        var sf = await StorageFile.GetFileFromPathAsync(captured.Path);
                        args.Data.SetStorageItems([sf], readOnly: mode == DragTransferMode.Copy);
                    }
                    else if (!string.IsNullOrWhiteSpace(captured.Path) && Directory.Exists(captured.Path))
                    {
                        var folder = await StorageFolder.GetFolderFromPathAsync(captured.Path);
                        args.Data.SetStorageItems([folder], readOnly: mode == DragTransferMode.Copy);
                    }
                    else if (!string.IsNullOrWhiteSpace(captured.Content))
                    {
                        args.Data.SetText(captured.Content);
                    }
                }
                catch
                {
                    _isInternalDragActive = false;
                }
                finally
                {
                    deferral.Complete();
                }
            };
            card.DropCompleted += InternalDrag_DropCompleted;

            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var stack = new StackPanel { Spacing = 2 };
            var badges = new List<string> { item.Kind.ToString() };
            if (item.IsSavedCopy) badges.Add("saved copy");
            if (item.Pinned) badges.Add("pinned");
            if (missing) badges.Add("File not found");

            stack.Children.Add(new TextBlock { Text = item.DisplayName, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            stack.Children.Add(new TextBlock
            {
                Text = string.Join(" · ", badges) + (item.Path is not null ? $" · {item.Path}" : ""),
                FontSize = 10,
                Foreground = missing ? (Brush)Application.Current.Resources["StatusBadBrush"] : (Brush)Application.Current.Resources["TextSecondaryBrush"],
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            row.Children.Add(stack);

            // FILE-9: Open, Show in folder, Copy, Copy path, Ask AI, Pin, Remove (NEVER deletes disk file!)
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            if (!missing && item.Path is not null)
            {
                var openBtn = new Button { Content = "Open", Style = (Style)Application.Current.Resources["PillActionButtonStyle"] };
                openBtn.Click += (_, _) => WindowsShellHelper.OpenFileOrFolder(captured.Path!);
                var folderBtn = new Button { Content = "Folder", Style = (Style)Application.Current.Resources["PillActionButtonStyle"] };
                folderBtn.Click += (_, _) => WindowsShellHelper.RevealInExplorer(captured.Path!);
                var copyFileBtn = new Button { Content = "Copy", Style = (Style)Application.Current.Resources["PillActionButtonStyle"] };
                copyFileBtn.Click += async (_, _) =>
                {
                    try
                    {
                        var dp = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
                        if (File.Exists(captured.Path!))
                            dp.SetStorageItems([await StorageFile.GetFileFromPathAsync(captured.Path!)], readOnly: true);
                        else if (Directory.Exists(captured.Path!))
                            dp.SetStorageItems([await StorageFolder.GetFolderFromPathAsync(captured.Path!)], readOnly: true);
                        Clipboard.SetContent(dp);
                        PublishToast("File Shelf", $"Copied {captured.DisplayName} to clipboard.");
                    }
                    catch { }
                };
                var pathBtn = new Button { Content = "Path", Style = (Style)Application.Current.Resources["PillActionButtonStyle"] };
                pathBtn.Click += (_, _) => ClipboardPrivacyReader.TrySetUnicodeText(_interop.Handle, captured.Path!);
                var aiBtn = new Button { Content = "Ask AI", Style = (Style)Application.Current.Resources["PillActionButtonStyle"] };
                aiBtn.Click += (_, _) => AttachFileToCommand(captured.Path!);
                actions.Children.Add(openBtn);
                actions.Children.Add(folderBtn);
                actions.Children.Add(copyFileBtn);
                actions.Children.Add(pathBtn);
                actions.Children.Add(aiBtn);
            }

            var pinBtn = new Button { Content = item.Pinned ? "Unpin" : "Pin", Style = (Style)Application.Current.Resources["PillActionButtonStyle"] };
            pinBtn.Click += async (_, _) => await _services.Shelf.SetPinnedAsync(captured.Id, !captured.Pinned);

            var remBtn = new Button { Content = "Remove", Style = (Style)Application.Current.Resources["PillActionButtonStyle"] };
            remBtn.Click += async (_, _) => await _services.Shelf.RemoveItemAsync(captured.Id);

            actions.Children.Add(pinBtn);
            actions.Children.Add(remBtn);
            Grid.SetColumn(actions, 1);
            row.Children.Add(actions);

            card.Child = row;
            ShelfItemsPanel.Children.Add(card);
        }
    }

    private void InternalDrag_DropCompleted(UIElement sender, DropCompletedEventArgs args)
    {
        _isInternalDragActive = false;
    }

    // FILE-2 & FILE-4: Drag ALL held disk files out together (Copy by default, Move only when Shift is held)
    private async void ShelfDragAll_DragStarting(UIElement sender, DragStartingEventArgs args)
    {
        _isInternalDragActive = true;
        var deferral = args.GetDeferral();
        try
        {
            var items = await _services.Shelf.ListItemsAsync();
            var storageItems = new List<IStorageItem>();
            foreach (var it in items)
            {
                if (string.IsNullOrWhiteSpace(it.Path)) continue;
                if (File.Exists(it.Path))
                    storageItems.Add(await StorageFile.GetFileFromPathAsync(it.Path));
                else if (Directory.Exists(it.Path))
                    storageItems.Add(await StorageFolder.GetFolderFromPathAsync(it.Path));
            }

            if (storageItems.Count == 0)
            {
                args.Cancel = true;
                _isInternalDragActive = false;
                return;
            }

            bool shiftDown = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                .HasFlag(global::Windows.UI.Core.CoreVirtualKeyStates.Down);
            var mode = ShelfRules.ResolveDragTransferMode(shiftDown);
            args.AllowedOperations = mode == DragTransferMode.Move
                ? DataPackageOperation.Copy | DataPackageOperation.Move
                : DataPackageOperation.Copy;
            args.Data.RequestedOperation = mode == DragTransferMode.Move
                ? DataPackageOperation.Move
                : DataPackageOperation.Copy;
            args.Data.SetStorageItems(storageItems, readOnly: mode == DragTransferMode.Copy);
        }
        catch
        {
            args.Cancel = true;
            _isInternalDragActive = false;
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async void ShelfClearUnpinned_Click(object sender, RoutedEventArgs e)
    {
        var items = await _services.Shelf.ListItemsAsync();
        foreach (var item in items.Where(i => !i.Pinned))
        {
            await _services.Shelf.RemoveItemAsync(item.Id);
        }
    }

    // ==================== AI TOOLS TAB ====================

    private async void RunBrainDump_Click(object sender, RoutedEventArgs e)
    {
        var raw = BrainDumpInput.Text?.Trim();
        if (string.IsNullOrWhiteSpace(raw)) return;
        if (!_services.HasApiKey)
        {
            PublishToast("AI", "Add an AI key in Settings > AI to use Brain Dump to Plan.");
            return;
        }

        BrainDumpPreviewList.Children.Clear();
        BrainDumpPreviewList.Children.Add(new TextBlock { Text = "Turning thoughts into a plan…", FontSize = 12 });

        var prevToolCts = _toolAiCts;
        _toolAiCts = null;
        if (prevToolCts is not null)
        {
            try { prevToolCts.Cancel(); } catch (ObjectDisposedException) { }
            prevToolCts.Dispose();
        }
        var toolCts = new CancellationTokenSource();
        _toolAiCts = toolCts;

        try
        {
            var plan = await _services.Ai.BrainDumpToPlanAsync(raw, toolCts.Token);
            _pendingBrainDumpTasks = plan.Tasks;
            BrainDumpPreviewList.Children.Clear();
            foreach (var item in plan.Tasks)
            {
                var due = string.IsNullOrWhiteSpace(item.DueLocal)
                    ? ""
                    : $" · Due {item.DueLocal}{(item.DueWasGuessed ? " (guessed)" : "")}";
                var cb = new CheckBox
                {
                    IsChecked = true,
                    Tag = item,
                    Content = $"{item.Title} [{item.Priority}, ~{item.EstimateMinutes}m]{due}"
                };
                BrainDumpPreviewList.Children.Add(cb);
            }
            SaveBrainDumpBtn.Visibility = plan.Tasks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            BrainDumpPreviewList.Children.Clear();
            BrainDumpPreviewList.Children.Add(new TextBlock { Text = ClaudeProvider.MapFriendlyError(ex), Foreground = (Brush)Application.Current.Resources["StatusBadBrush"], FontSize = 12 });
        }
    }

    private async void SaveBrainDumpTasks_Click(object sender, RoutedEventArgs e)
    {
        int saved = 0;
        foreach (var child in BrainDumpPreviewList.Children)
        {
            if (child is CheckBox { IsChecked: true, Tag: PlanItem item })
            {
                DateTimeOffset? dueUtc = DateTimeOffset.TryParse(item.DueLocal, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed)
                    ? parsed.ToUniversalTime()
                    : null;

                await _services.Tasks.SaveTaskAsync(new TaskRecord(
                    Guid.NewGuid().ToString("N"),
                    item.Title,
                    dueUtc,
                    item.DueWasGuessed,
                    item.Priority,
                    item.EstimateMinutes,
                    null,
                    DateTimeOffset.UtcNow));
                saved++;
            }
        }

        BrainDumpInput.Text = string.Empty;
        BrainDumpPreviewList.Children.Clear();
        SaveBrainDumpBtn.Visibility = Visibility.Collapsed;
        PublishToast("Plan Saved", $"Saved {saved} task(s) to Tasks tab.");
    }

    private async void RunReplyForMe_Click(object sender, RoutedEventArgs e)
    {
        var incoming = ReplyIncomingBox.Text?.Trim();
        var intent = ReplyIntentBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(incoming) || string.IsNullOrWhiteSpace(intent)) return;

        _capturedSelection = null;
        _attachedFilePath = null;
        _attachedCustomLabel = "Incoming message";
        _attachedCustomText = incoming;
        OpenCommandPalette(intent);
        await RunCommandAiAsync(intent, "reply", useWebSearch: false, thinkHarder: false);
    }

    // ==================== SYSTEM TRAY MENU HANDLERS (SHL-10) ====================

    private void TrayOpenCommand_Click(object sender, RoutedEventArgs e) => OpenCommandPalette();
    private void TrayOpenPanel_Click(object sender, RoutedEventArgs e) => _services.StateMachine.OpenPanel(allowFromHidden: true);
    private async void TrayNewNote_Click(object sender, RoutedEventArgs e) => await OpenNewStickyNoteAsync();
    private void TrayWatchThis_Click(object sender, RoutedEventArgs e) => LaunchWatchThisSelection();

    private void TrayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_services.IsCurrentlyPaused())
        {
            _services.ResumeFromPause();
            TrayPauseItem.Text = "Pause for 1 hour";
            _services.Logger.Info("Tray", "resumed");
            PublishToast("Islewatch", "Resumed alerts.");
        }
        else
        {
            _services.PauseFor(TimeSpan.FromHours(1));
            TrayPauseItem.Text = "Resume alerts";
            _services.Logger.Info("Tray", "paused_1h");
            PublishToast("Islewatch", "Paused alerts for 1 hour.");
        }
    }

    private void TraySettings_Click(object sender, RoutedEventArgs e)
    {
        _services.Logger.Info("Tray", "settings_open");
        var settingsWin = new SettingsWindow(_services, this);
        settingsWin.Activate();
    }

    private void TrayFirstRun_Click(object sender, RoutedEventArgs e)
    {
        var firstRun = new FirstRunWindow(_services, this);
        firstRun.Activate();
    }

    private async void TrayQuit_Click(object sender, RoutedEventArgs e)
    {
        _services.Logger.Info("Tray", "quit_requested");
        if (Application.Current is App app)
        {
            await app.ShutdownGracefullyAsync();
        }
    }
}
