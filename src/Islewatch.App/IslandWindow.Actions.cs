using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using Islewatch.Ai;
using Islewatch.App.Windows;
using Islewatch.Core.Ai;
using Islewatch.Core.Contracts;
using Islewatch.Core.Events;
using Islewatch.Core.Notes;
using Islewatch.Core.Shelf;
using Islewatch.Core.State;
using Islewatch.Core.Watch;
using Islewatch.Storage.Repositories;
using Islewatch.Windows.Interop;
using Islewatch.Windows.Media;
using Islewatch.Windows.Notifications;
using Islewatch.Windows.Shell;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;
using Windows.UI;

namespace Islewatch.App;

public sealed partial class IslandWindow
{
    // ==================== COMMAND PALETTE, SEARCH & STREAMING AI ====================

    public void OpenCommandPalette(string? prefillQuery = null)
    {
        _services.StateMachine.OnMainShortcutPressed(allowFromHidden: true);
        if (!string.IsNullOrEmpty(prefillQuery))
        {
            CommandInputBox.Text = prefillQuery;
        }
        UpdateCommandAttachmentChip();
        CommandInputBox.Focus(FocusState.Programmatic);
    }

    public async Task OpenCommandWithSelectionAsync()
    {
        var sel = await SelectionAndPasteInterop.CaptureSelectionAsync(_interop.Handle, _clipboardReader);
        _capturedSelection = sel;
        _attachedFilePath = null;
        _attachedCustomLabel = null;
        _attachedCustomText = null;
        _attachedImageBytes = null;
        OpenCommandPalette();
    }

    private void UpdateCommandAttachmentChip()
    {
        if (_capturedSelection is not null)
        {
            int words = Islewatch.Core.SmartCopy.LongTextRule.CountWords(_capturedSelection.Text);
            CommandAttachmentChipText.Text = $"Selected text, {words} words";
            CommandContextBar.Visibility = Visibility.Visible;
        }
        else if (!string.IsNullOrWhiteSpace(_attachedFilePath))
        {
            CommandAttachmentChipText.Text = $"File: {Path.GetFileName(_attachedFilePath)}";
            CommandContextBar.Visibility = Visibility.Visible;
        }
        else if (!string.IsNullOrWhiteSpace(_attachedCustomLabel))
        {
            CommandAttachmentChipText.Text = _attachedCustomLabel;
            CommandContextBar.Visibility = Visibility.Visible;
        }
        else
        {
            CommandContextBar.Visibility = Visibility.Collapsed;
        }
    }

    private void RemoveCommandAttachment_Click(object sender, RoutedEventArgs e)
    {
        _capturedSelection = null;
        _attachedFilePath = null;
        _attachedCustomLabel = null;
        _attachedCustomText = null;
        _attachedImageBytes = null;
        UpdateCommandAttachmentChip();
    }

    private async void CommandInputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var query = CommandInputBox.Text?.Trim() ?? string.Empty;
        var prevCts = _searchCts;
        _searchCts = null;
        if (prevCts is not null)
        {
            try { prevCts.Cancel(); } catch (ObjectDisposedException) { }
            prevCts.Dispose();
        }

        if (string.IsNullOrEmpty(query))
        {
            ClearCommandResults();
            return;
        }

        var myCts = new CancellationTokenSource();
        _searchCts = myCts;
        var ct = myCts.Token;

        try
        {
            var hits = await _services.Search.SearchAsync(query, maxResults: 8, ct);
            if (ct.IsCancellationRequested) return;

            _currentSearchHits = hits;
            RenderSearchHits(hits);
        }
        catch (OperationCanceledException) { }
    }

    private async void CommandInputBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        var query = CommandInputBox.Text?.Trim() ?? string.Empty;

        if (e.Key == VirtualKey.Tab)
        {
            // SRC-3 / AI-1: Tab sends text to AI streaming directly into Command
            e.Handled = true;
            await RunCommandAiAsync(query, "ask", useWebSearch: false, thinkHarder: false);
        }
        else if (e.Key == VirtualKey.Enter)
        {
            var ctrlDown = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
                .HasFlag(global::Windows.UI.Core.CoreVirtualKeyStates.Down);

            e.Handled = true;
            if (ctrlDown && !string.IsNullOrWhiteSpace(query))
            {
                // SRC-3: Ctrl+Enter searches web in browser
                WindowsShellHelper.OpenSafeUrl($"https://www.google.com/search?q={Uri.EscapeDataString(query)}");
                _services.StateMachine.OnEscapePressed(false);
            }
            else if (_currentSearchHits.Count > 0)
            {
                await ExecuteSearchHitAsync(_currentSearchHits[0]);
            }
            else if (!string.IsNullOrWhiteSpace(query))
            {
                await RunCommandAiAsync(query, "ask", useWebSearch: false, thinkHarder: false);
            }
        }
    }

    private void RenderSearchHits(IReadOnlyList<SearchHit> hits)
    {
        CommandAiResultPanel.Visibility = Visibility.Collapsed;
        CommandResultsList.Children.Clear();

        if (hits.Count == 0)
        {
            CommandResultsScroller.Visibility = Visibility.Collapsed;
            _services.StateMachine.SetCommandContentHeight(CommandContextBar.Visibility == Visibility.Visible ? 108 : IslandMetrics.CommandBaseHeight);
            return;
        }

        for (int i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            var row = new Grid
            {
                Padding = new Thickness(10, 7, 10, 7),
                CornerRadius = new CornerRadius(10),
                Background = i == 0
                    ? new SolidColorBrush(Color.FromArgb(42, 76, 155, 255))
                    : new SolidColorBrush(Color.FromArgb(18, 255, 255, 255))
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var icon = new FontIcon { Glyph = hit.IconGlyph ?? "\uE721", FontSize = 14, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(icon, 0);
            row.Children.Add(icon);

            var textStack = new StackPanel { Spacing = 1 };
            textStack.Children.Add(new TextBlock { Text = hit.Title, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            textStack.Children.Add(new TextBlock { Text = hit.Subtitle, FontSize = 11, Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"], TextTrimming = TextTrimming.CharacterEllipsis });
            Grid.SetColumn(textStack, 1);
            row.Children.Add(textStack);

            // SRC-5: File actions (Open, Show in folder, Copy path, Ask AI)
            var actionsPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            if (hit.Kind == SearchHitKind.File)
            {
                var folderBtn = new Button { Content = "Folder", Style = (Style)Application.Current.Resources["PillActionButtonStyle"] };
                folderBtn.Click += (_, _) => WindowsShellHelper.RevealInExplorer(hit.Target);
                var pathBtn = new Button { Content = "Copy path", Style = (Style)Application.Current.Resources["PillActionButtonStyle"] };
                pathBtn.Click += (_, _) => ClipboardPrivacyReader.TrySetUnicodeText(_interop.Handle, hit.Target);
                var aiBtn = new Button { Content = "Ask AI", Style = (Style)Application.Current.Resources["PillActionButtonStyle"] };
                aiBtn.Click += (_, _) => AttachFileToCommand(hit.Target);
                actionsPanel.Children.Add(folderBtn);
                actionsPanel.Children.Add(pathBtn);
                actionsPanel.Children.Add(aiBtn);
            }
            Grid.SetColumn(actionsPanel, 2);
            row.Children.Add(actionsPanel);

            var captured = hit;
            row.Tapped += async (_, _) => await ExecuteSearchHitAsync(captured);
            CommandResultsList.Children.Add(row);
        }

        CommandResultsScroller.Visibility = Visibility.Visible;
        double targetHeight = Math.Min(IslandMetrics.CommandMaxHeight, 76 + (hits.Count * 50) + (CommandContextBar.Visibility == Visibility.Visible ? 38 : 0));
        _services.StateMachine.SetCommandContentHeight(targetHeight);
    }

    private async Task ExecuteSearchHitAsync(SearchHit hit)
    {
        switch (hit.Kind)
        {
            case SearchHitKind.Calculation:
                ClipboardPrivacyReader.TrySetUnicodeText(_interop.Handle, hit.Target);
                PublishToast("Calculator", $"Copied {hit.Target}");
                _services.StateMachine.OnEscapePressed(false);
                break;

            case SearchHitKind.TimerCommand:
                var parts = hit.Target.Split('|', 2);
                if (parts.Length == 2 && long.TryParse(parts[0], out var secs))
                {
                    var (_, msg, _) = await _services.Tasks.CreateTimerAsync(TimeSpan.FromSeconds(secs), parts[1]);
                    PublishToast("Timer", msg);
                }
                _services.StateMachine.OnEscapePressed(false);
                break;

            case SearchHitKind.Application:
            case SearchHitKind.WindowsSetting:
                WindowsShellHelper.LaunchAppByAumidOrPath(hit.Target);
                await _services.Search.RecordLaunchAsync(hit.Target);
                _services.StateMachine.OnEscapePressed(false);
                break;

            case SearchHitKind.File:
                WindowsShellHelper.OpenFileOrFolder(hit.Target);
                await _services.Search.RecordLaunchAsync(hit.Target);
                _services.StateMachine.OnEscapePressed(false);
                break;

            case SearchHitKind.OpenWindow:
                if (nint.TryParse(hit.Target, out var hwnd))
                {
                    WindowListService.ActivateWindow(hwnd);
                }
                _services.StateMachine.OnEscapePressed(false);
                break;

            case SearchHitKind.Note:
                var note = await _services.Notes.GetByIdAsync(hit.Target);
                if (note is not null)
                {
                    _services.StateMachine.OpenPanel(allowFromHidden: true);
                    _services.StateMachine.OnPanelBodyClicked();
                    _interop.AllowPanelFocus();
                    SwitchPanelTab("Notes");
                    LoadNoteIntoEditor(note);
                }
                break;
        }
    }

    private void ClearCommandResults()
    {
        _currentSearchHits = [];
        CommandResultsList.Children.Clear();
        CommandResultsScroller.Visibility = Visibility.Collapsed;
        CommandAiResultPanel.Visibility = Visibility.Collapsed;
        _services.StateMachine.SetCommandContentHeight(CommandContextBar.Visibility == Visibility.Visible ? 108 : IslandMetrics.CommandBaseHeight);
    }

    private async void CommandAskAi_Click(object sender, RoutedEventArgs e) =>
        await RunCommandAiAsync(CommandInputBox.Text?.Trim() ?? string.Empty, "ask", useWebSearch: false, thinkHarder: false);

    private async void CommandAskWebAi_Click(object sender, RoutedEventArgs e) =>
        await RunCommandAiAsync(CommandInputBox.Text?.Trim() ?? string.Empty, "web", useWebSearch: true, thinkHarder: false);

    private async void AiQuickAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string tag)
        {
            await RunCommandAiAsync(CommandInputBox.Text?.Trim() ?? string.Empty, tag, useWebSearch: false, thinkHarder: false);
        }
    }

    private async Task RunCommandAiAsync(string query, string action, bool useWebSearch, bool thinkHarder)
    {
        _aiCts?.Cancel();
        _aiCts = null;

        _lastAiQuery = query;
        _lastAiAction = action;
        _lastAiUseWeb = useWebSearch;

        CommandResultsScroller.Visibility = Visibility.Collapsed;
        CommandAiResultPanel.Visibility = Visibility.Visible;
        AiResponseText.Text = string.Empty;
        AiCitationsPanel.Children.Clear();
        AiCitationsPanel.Visibility = Visibility.Collapsed;
        AiResultActionsBar.Visibility = Visibility.Collapsed;
        AiFollowUpBar.Visibility = Visibility.Collapsed;
        AiOpenSettingsBtn.Visibility = Visibility.Collapsed;
        AiThinkingRing.IsActive = true;
        AiThinkingRing.Visibility = Visibility.Visible;
        AiCancelBtn.Visibility = Visibility.Visible;
        AiStatusLabel.Text = useWebSearch || thinkHarder ? "Thinking deeply…" : "Working…";
        _services.StateMachine.SetCommandContentHeight(400);

        if (!_services.HasApiKey)
        {
            AiThinkingRing.IsActive = false;
            AiThinkingRing.Visibility = Visibility.Collapsed;
            AiCancelBtn.Visibility = Visibility.Collapsed;
            AiOpenSettingsBtn.Visibility = Visibility.Visible;
            AiStatusLabel.Text = "Add an AI key to use this";
            AiResponseText.Text = "Open Settings > AI to add your Anthropic API key. Local search, calculator, timers, notes, file shelf, and Watch This all work without a key.";
            return;
        }

        var myCts = new CancellationTokenSource();
        _aiCts = myCts;
        var ct = myCts.Token;

        // Blocker #2: thread-safe flag instead of reading DependencyProperty AiResponseText.Text from thread-pool!
        bool receivedFirstChunk = false;
        _ = Task.Delay(TimeSpan.FromSeconds(10), ct).ContinueWith(t =>
        {
            if (!t.IsCanceled && !Volatile.Read(ref receivedFirstChunk))
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (ReferenceEquals(_aiCts, myCts) && !Volatile.Read(ref receivedFirstChunk))
                    {
                        AiStatusLabel.Text = "Still working…";
                    }
                });
            }
        }, TaskScheduler.Default);

        try
        {
            var attachments = await BuildAttachmentsAsync(ct);
            var primaryText = _capturedSelection?.Text ?? _attachedCustomText ?? (attachments.Count > 0 ? attachments[0].TextContent : null) ?? query;

            IAsyncEnumerable<AiStreamChunk> stream;
            if (action == "summarise")
            {
                stream = _services.Ai.SummariseAsync(CommandAttachmentChipText.Text ?? "Content", primaryText, ct);
            }
            else if (action.StartsWith("rewrite:", StringComparison.Ordinal))
            {
                var instr = string.IsNullOrWhiteSpace(query) ? action["rewrite:".Length..] : query;
                stream = _services.Ai.RewriteAsync(primaryText, instr, ct);
            }
            else if (action == "translate")
            {
                var lang = await _services.Settings.GetAsync("ai.translate_language", ct) ?? CultureInfo.CurrentUICulture.EnglishName;
                stream = _services.Ai.TranslateAsync(primaryText, lang, ct);
            }
            else if (action == "explain")
            {
                stream = _services.Ai.ExplainAsync(primaryText, ct);
            }
            else if (action == "reply")
            {
                var samples = await LoadWritingSamplesAsync(ct);
                var intent = string.IsNullOrWhiteSpace(query) ? "Acknowledge politely" : query;
                stream = _services.Ai.ReplyForMeAsync(primaryText, intent, samples, ct);
            }
            else
            {
                var prompt = string.IsNullOrWhiteSpace(query) ? "Help with the attached content." : query;
                stream = _services.Ai.AskAsync(prompt, attachments, useWebSearch, thinkHarder, ct);
            }

            var sb = new StringBuilder();
            // High #4: await foreach resumes on UI thread directly (no nested TryEnqueue race hiding action buttons!)
            await foreach (var chunk in stream.WithCancellation(ct))
            {
                if (!ReferenceEquals(_aiCts, myCts)) break;

                if (!string.IsNullOrEmpty(chunk.TextDelta))
                {
                    Volatile.Write(ref receivedFirstChunk, true);
                    sb.Append(chunk.TextDelta);
                    AiThinkingRing.IsActive = false;
                    AiThinkingRing.Visibility = Visibility.Collapsed;
                    AiStatusLabel.Text = useWebSearch ? "Web answer" : "Answer";
                    AiResponseText.Text = sb.ToString();
                }

                if (chunk.Citation is not null)
                {
                    AddCitationChip(chunk.Citation);
                }
            }

            if (ReferenceEquals(_aiCts, myCts))
            {
                _lastAiAnswer = sb.ToString();
                AiStatusLabel.Text = "Done";
            }
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_aiCts, myCts))
            {
                AiStatusLabel.Text = "Stopped";
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_aiCts, myCts))
            {
                AiStatusLabel.Text = ClaudeProvider.MapFriendlyError(ex);
                if (AiStatusLabel.Text.Contains("key", StringComparison.OrdinalIgnoreCase))
                {
                    AiOpenSettingsBtn.Visibility = Visibility.Visible;
                }
            }
            _services.Logger.Warn("AI", ex.GetType().Name);
        }
        finally
        {
            // High #4: only mutate UI if this request is still the active one
            if (ReferenceEquals(_aiCts, myCts))
            {
                _aiCts = null;
                AiThinkingRing.IsActive = false;
                AiThinkingRing.Visibility = Visibility.Collapsed;
                AiCancelBtn.Visibility = Visibility.Collapsed;
                AiReplaceBtn.Visibility = _capturedSelection is not null ? Visibility.Visible : Visibility.Collapsed;
                bool hasText = !string.IsNullOrWhiteSpace(AiResponseText.Text);
                AiResultActionsBar.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
                AiFollowUpBar.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
            }
        }
    }

    private async Task<IReadOnlyList<AiAttachment>> BuildAttachmentsAsync(CancellationToken ct)
    {
        var list = new List<AiAttachment>();
        if (_capturedSelection is not null)
        {
            list.Add(new AiAttachment("Selected text", AiAttachmentKind.Text, TextContent: _capturedSelection.Text));
        }
        else if (!string.IsNullOrWhiteSpace(_attachedFilePath) && File.Exists(_attachedFilePath))
        {
            var extracted = await DocumentTextExtractor.ExtractAsync(_attachedFilePath, ct);
            var label = extracted.WasTruncated ? $"{extracted.FileName} (first 100k chars)" : extracted.FileName;
            list.Add(new AiAttachment(label, AiAttachmentKind.FileText, TextContent: extracted.Text));
        }
        else if (!string.IsNullOrWhiteSpace(_attachedCustomText))
        {
            list.Add(new AiAttachment(_attachedCustomLabel ?? "Attached content", AiAttachmentKind.Text, TextContent: _attachedCustomText));
        }
        else if (_attachedImageBytes is { Length: > 0 })
        {
            list.Add(new AiAttachment(_attachedCustomLabel ?? "Dropped image", AiAttachmentKind.ImagePng, BinaryContent: _attachedImageBytes));
        }
        return list;
    }

    private void AddCitationChip(WebCitation cit)
    {
        // SEC-5: Show real destination in tooltip and open http/https only
        var btn = new Button
        {
            Content = $"[{cit.Index}] {cit.Title}",
            Style = (Style)Application.Current.Resources["PillActionButtonStyle"]
        };
        ToolTipService.SetToolTip(btn, cit.Url);
        btn.Click += (_, _) => WindowsShellHelper.OpenSafeUrl(cit.Url);
        AiCitationsPanel.Children.Add(btn);
        AiCitationsPanel.Visibility = Visibility.Visible;
    }

    private void AiCancel_Click(object sender, RoutedEventArgs e) => _aiCts?.Cancel();

    private async void AiReplace_Click(object sender, RoutedEventArgs e)
    {
        if (_capturedSelection is null || string.IsNullOrWhiteSpace(AiResponseText.Text)) return;

        var targetHwnd = _capturedSelection.SourceHwnd;
        var text = AiResponseText.Text;
        _services.StateMachine.OnEscapePressed(false);

        var result = await SelectionAndPasteInterop.SafeReplaceSelectionAsync(_interop.Handle, targetHwnd, text, _clipboardReader);
        if (result != ReplaceResultKind.Replaced)
        {
            PublishToast("AI Replace", "Original window wasn't active — result copied to clipboard instead.");
        }
    }

    private void AiCopy_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(AiResponseText.Text))
        {
            ClipboardPrivacyReader.TrySetUnicodeText(_interop.Handle, AiResponseText.Text);
            PublishToast("Copied", "AI result copied to clipboard.");
        }
    }

    private async void AiTryAgain_Click(object sender, RoutedEventArgs e) =>
        await RunCommandAiAsync(_lastAiQuery, _lastAiAction, _lastAiUseWeb, thinkHarder: false);

    private async void AiThinkHarder_Click(object sender, RoutedEventArgs e) =>
        await RunCommandAiAsync(_lastAiQuery, _lastAiAction, _lastAiUseWeb, thinkHarder: true);

    private async void AiSaveAsNote_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(AiResponseText.Text)) return;
        await _services.Notes.CreateNoteAsync(NoteType.Text, string.IsNullOrWhiteSpace(_lastAiQuery) ? "AI Result" : _lastAiQuery, AiResponseText.Text);
        PublishToast("Notes", "Saved AI answer as a note.");
    }

    private async void AiFollowUpBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            await SendAiFollowUpAsync();
        }
    }

    private async void AiFollowUpSend_Click(object sender, RoutedEventArgs e) => await SendAiFollowUpAsync();

    private async Task SendAiFollowUpAsync()
    {
        var followUp = AiFollowUpBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(followUp)) return;
        AiFollowUpBox.Text = string.Empty;

        // Carry prior AI answer cleanly as untrusted context so follow-ups stay accurate (AI-7)
        _attachedCustomLabel = "Previous answer";
        _attachedCustomText = _lastAiAnswer;
        _attachedImageBytes = null;
        _capturedSelection = null;
        _attachedFilePath = null;
        UpdateCommandAttachmentChip();
        await RunCommandAiAsync(followUp, "ask", _lastAiUseWeb, thinkHarder: false);
    }

    // ==================== DRAG & DROP (FILE-1..FILE-11) ====================

    private void RootCanvas_DragEnter(object sender, DragEventArgs e)
    {
        if (_isInternalDragActive)
        {
            e.AcceptedOperation = DataPackageOperation.None;
            e.Handled = true;
            return;
        }
        _dragLeaveTimer.Stop();
        _services.StateMachine.OnDragEntered();
        e.AcceptedOperation = DataPackageOperation.Copy;
    }

    private void RootCanvas_DragOver(object sender, DragEventArgs e)
    {
        if (_isInternalDragActive)
        {
            e.AcceptedOperation = DataPackageOperation.None;
            e.Handled = true;
            return;
        }
        _dragLeaveTimer.Stop();
        if (_services.StateMachine.CurrentState != IslandState.Drop)
        {
            _services.StateMachine.OnDragEntered();
        }
        e.AcceptedOperation = DataPackageOperation.Copy;
    }

    private void RootCanvas_DragLeave(object sender, DragEventArgs e)
    {
        if (_isInternalDragActive)
        {
            e.Handled = true;
            return;
        }
        // Fix #3: 80ms debounce prevents child DropZone transitions from collapsing DropView!
        _dragLeaveTimer.Stop();
        _dragLeaveTimer.Start();
    }

    private async void RootCanvas_Drop(object sender, DragEventArgs e)
    {
        if (_isInternalDragActive)
        {
            e.Handled = true;
            return;
        }
        _dragLeaveTimer.Stop();
        var deferral = e.GetDeferral();
        try
        {
            // Default drop anywhere on the notch acts as Hold
            await HandleDropOnTargetAsync(DropTargetKind.Hold, e.DataView);
        }
        catch (Exception ex)
        {
            _services.Logger.Error("Drop", "root_drop_failed", ex);
            _services.StateMachine.OnDragLeftOrCancelled();
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void DropZone_DragEnter(object sender, DragEventArgs e)
    {
        if (_isInternalDragActive)
        {
            e.AcceptedOperation = DataPackageOperation.None;
            e.Handled = true;
            return;
        }
        _dragLeaveTimer.Stop();
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.Handled = true;
        if (sender is Border b)
        {
            b.Background = new SolidColorBrush(Color.FromArgb(64, 76, 155, 255));
        }
    }

    private void DropZone_DragOver(object sender, DragEventArgs e)
    {
        if (_isInternalDragActive)
        {
            e.AcceptedOperation = DataPackageOperation.None;
            e.Handled = true;
            return;
        }
        _dragLeaveTimer.Stop();
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.Handled = true;
    }

    private void DropZone_DragLeave(object sender, DragEventArgs e)
    {
        if (_isInternalDragActive)
        {
            e.Handled = true;
            return;
        }
        e.Handled = true;
        if (sender is Border b)
        {
            b.Background = b.Tag?.ToString() == "Hold"
                ? new SolidColorBrush(Color.FromArgb(36, 76, 155, 255))
                : new SolidColorBrush(Color.FromArgb(24, 255, 255, 255));
        }
        _dragLeaveTimer.Stop();
        _dragLeaveTimer.Start();
    }

    private async void DropZone_Drop(object sender, DragEventArgs e)
    {
        if (_isInternalDragActive)
        {
            e.Handled = true;
            return;
        }
        _dragLeaveTimer.Stop();
        e.Handled = true;
        if (sender is Border b)
        {
            b.Background = b.Tag?.ToString() == "Hold"
                ? new SolidColorBrush(Color.FromArgb(36, 76, 155, 255))
                : new SolidColorBrush(Color.FromArgb(24, 255, 255, 255));
        }
        var kind = (sender as FrameworkElement)?.Tag?.ToString() switch
        {
            "AskAi" => DropTargetKind.AskAi,
            "Note" => DropTargetKind.Note,
            "CopyPath" => DropTargetKind.CopyPath,
            _ => DropTargetKind.Hold
        };
        var deferral = e.GetDeferral();
        try
        {
            await HandleDropOnTargetAsync(kind, e.DataView);
        }
        catch (Exception ex)
        {
            _services.Logger.Error("Drop", "zone_drop_failed", ex);
            _services.StateMachine.OnDragLeftOrCancelled();
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async Task HandleDropOnTargetAsync(DropTargetKind target, DataPackageView data)
    {
        var paths = new List<string>();
        string? droppedText = null;
        byte[]? virtualImageBytes = null;

        if (data.Contains(StandardDataFormats.StorageItems))
        {
            var items = await data.GetStorageItemsAsync();
            foreach (var item in items)
            {
                if (!string.IsNullOrWhiteSpace(item.Path))
                {
                    paths.Add(item.Path);
                }
            }
        }
        else if (data.Contains(StandardDataFormats.Bitmap))
        {
            // FILE-7: virtual image dropped from browser/app -> transcode to valid PNG bytes (handles raw BMP/DIB too)
            try
            {
                var streamRef = await data.GetBitmapAsync();
                using var srcStream = await streamRef.OpenReadAsync();
                var decoder = await global::Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(srcStream);
                using var swBmp = await decoder.GetSoftwareBitmapAsync(
                    global::Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                    global::Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied);
                using var pngStream = new global::Windows.Storage.Streams.InMemoryRandomAccessStream();
                var encoder = await global::Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
                    global::Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, pngStream);
                encoder.SetSoftwareBitmap(swBmp);
                await encoder.FlushAsync();
                pngStream.Seek(0);
                var len = (uint)Math.Min(pngStream.Size, 20 * 1024 * 1024);
                if (len > 0)
                {
                    virtualImageBytes = new byte[len];
                    await pngStream.ReadAsync(virtualImageBytes.AsBuffer(), len, global::Windows.Storage.Streams.InputStreamOptions.None);
                }
            }
            catch { }
        }
        else if (data.Contains(StandardDataFormats.WebLink))
        {
            var uri = await data.GetWebLinkAsync();
            droppedText = uri.AbsoluteUri;
        }
        else if (data.Contains(StandardDataFormats.Text))
        {
            droppedText = await data.GetTextAsync();
        }

        string summary;
        switch (target)
        {
            case DropTargetKind.Hold:
                foreach (var p in paths) await _services.Shelf.HoldDiskPathAsync(p);
                if (paths.Count == 0 && virtualImageBytes is not null)
                    await _services.Shelf.HoldVirtualBytesAsync($"dropped-image-{DateTime.Now:HHmmss}.png", virtualImageBytes);
                else if (paths.Count == 0 && !string.IsNullOrWhiteSpace(droppedText))
                    await _services.Shelf.HoldLinkOrTextAsync(droppedText);
                summary = paths.Count > 0 ? $"Held {paths.Count} item(s) on shelf" : "Saved item to shelf";
                break;

            case DropTargetKind.CopyPath:
                var joined = paths.Count > 0 ? string.Join(Environment.NewLine, paths) : (droppedText ?? string.Empty);
                ClipboardPrivacyReader.TrySetUnicodeText(_interop.Handle, joined);
                summary = paths.Count > 1 ? $"Copied {paths.Count} paths" : "Copied path to clipboard";
                break;

            case DropTargetKind.Note:
                if (paths.Count == 0 && virtualImageBytes is { Length: > 0 })
                {
                    Directory.CreateDirectory(_services.Database.AttachmentsDirectory);
                    var imgFileName = $"dropped-image-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.png";
                    var imgPath = Path.Combine(_services.Database.AttachmentsDirectory, imgFileName);
                    await File.WriteAllBytesAsync(imgPath, virtualImageBytes);
                    var imgNote = await _services.Notes.CreateNoteAsync(NoteType.Text, "Dropped image", $"![Dropped image]({imgFileName})");
                    await _services.NoteRepository.AddAttachmentAsync(new NoteAttachmentRecord(Guid.NewGuid().ToString("N"), imgNote.Id, imgPath, true));
                    summary = "Attached dropped image to note";
                }
                else
                {
                    var body = paths.Count > 0 ? string.Join(Environment.NewLine, paths) : (droppedText ?? string.Empty);
                    var noteTitle = paths.Count > 0 ? Path.GetFileName(paths[0]) : "Dropped note";
                    var created = await _services.Notes.CreateNoteAsync(NoteType.Text, noteTitle, body);
                    foreach (var p in paths)
                    {
                        await _services.NoteRepository.AddAttachmentAsync(new NoteAttachmentRecord(Guid.NewGuid().ToString("N"), created.Id, p, false));
                    }
                    summary = $"Attached to note: {noteTitle}";
                }
                break;

            case DropTargetKind.AskAi:
                _services.StateMachine.OnDragLeftOrCancelled();
                if (paths.Count > 0)
                {
                    AttachFileToCommand(paths[0]);
                }
                else if (virtualImageBytes is { Length: > 0 })
                {
                    _capturedSelection = null;
                    _attachedFilePath = null;
                    _attachedCustomText = null;
                    _attachedImageBytes = virtualImageBytes;
                    _attachedCustomLabel = "Dropped image";
                    OpenCommandPalette();
                }
                else if (!string.IsNullOrWhiteSpace(droppedText))
                {
                    _capturedSelection = null;
                    _attachedFilePath = null;
                    _attachedImageBytes = null;
                    _attachedCustomLabel = "Dropped text";
                    _attachedCustomText = droppedText;
                    OpenCommandPalette();
                }
                return;

            default:
                summary = "Done";
                break;
        }

        var dropEv = new IslandEvent(
            Id: $"drop:{Guid.NewGuid():N}",
            Source: "File Shelf",
            Priority: EventPriority.UserRequestedResult,
            ShowFor: IslandStateMachine.DropResultDuration,
            Payload: summary,
            At: DateTimeOffset.UtcNow);

        // High #5: Bind alert text/icon/buttons BEFORE transitioning Drop -> Alert!
        BindAlertView(dropEv);
        _services.StateMachine.OnItemDropped(dropEv);
        _alertTimer.Interval = IslandStateMachine.DropResultDuration;
        _alertTimer.Start();
    }

    private void AttachFileToCommand(string path)
    {
        _capturedSelection = null;
        _attachedFilePath = path;
        _attachedCustomLabel = null;
        _attachedCustomText = null;
        _attachedImageBytes = null;
        OpenCommandPalette();
    }

    // ==================== SMART COPY ACTIONS ====================

    private async void ExecuteSmartCopyAction(SmartCopyAction act, string text)
    {
        DismissCurrentAlert(wasIgnored: false);
        try
        {
            switch (act.Id)
            {
                case "open_url":
                    WindowsShellHelper.OpenSafeUrl(act.Argument);
                    break;

                case "copy_clean_url":
                case "copy_text":
                case "copy_table":
                    ClipboardPrivacyReader.TrySetUnicodeText(_interop.Handle, act.Argument);
                    PublishToast("Smart Copy", "Copied to clipboard.");
                    break;

                case "save_csv":
                    var csvPath = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                        $"table-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
                    await File.WriteAllTextAsync(csvPath, act.Argument, Encoding.UTF8);
                    PublishToast("Smart Copy", $"Saved CSV: {Path.GetFileName(csvPath)}");
                    WindowsShellHelper.RevealInExplorer(csvPath);
                    break;

                case "web_search":
                    WindowsShellHelper.OpenSafeUrl($"https://www.google.com/search?q={Uri.EscapeDataString(act.Argument)}");
                    break;

                case "remind_date":
                    if (DateTimeOffset.TryParse(act.Argument, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dueUtc))
                    {
                        await _services.Tasks.SaveTaskAsync(new TaskRecord(
                            Guid.NewGuid().ToString("N"),
                            $"Reminder: {text}",
                            dueUtc,
                            false,
                            "normal",
                            null,
                            null,
                            DateTimeOffset.UtcNow));
                        PublishToast("Reminder set", $"Due {dueUtc.ToLocalTime():g}");
                    }
                    break;

                case "summarize_url":
                    _capturedSelection = null;
                    _attachedFilePath = null;
                    _attachedImageBytes = null;
                    _attachedCustomLabel = "Web page URL";
                    _attachedCustomText = act.Argument;
                    OpenCommandPalette("Summarise this web page");
                    // Medium #10: Keep untrusted URL strictly inside <content> attachment, never interpolated into query prompt!
                    await RunCommandAiAsync("Summarise the attached web page URL.", "web", useWebSearch: true, thinkHarder: false);
                    break;

                case "ai_explain":
                case "ai_translate":
                case "ai_summarise":
                case "ai_rewrite":
                    _capturedSelection = null;
                    _attachedFilePath = null;
                    _attachedImageBytes = null;
                    _attachedCustomLabel = "Copied text";
                    _attachedCustomText = text;
                    OpenCommandPalette();
                    var actionKey = act.Id switch
                    {
                        "ai_explain" => "explain",
                        "ai_translate" => "translate",
                        "ai_summarise" => "summarise",
                        _ => "rewrite:improve clarity"
                    };
                    await RunCommandAiAsync(string.Empty, actionKey, useWebSearch: false, thinkHarder: false);
                    break;

                case "convert_currency":
                    WindowsShellHelper.OpenSafeUrl($"https://www.google.com/search?q={Uri.EscapeDataString(act.Argument + " currency convert")}");
                    break;
            }
        }
        catch (Exception ex)
        {
            _services.Logger.Error("SmartCopy", "action_failed", ex);
            PublishToast("Smart Copy", "Could not complete that action.");
        }
    }

    // ==================== WATCH THIS & SCREENSHOT SELECTION ====================

    public void LaunchWatchThisSelection()
    {
        var modeTag = (WatchModeCombo?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Progress";
        var watchMode = modeTag switch
        {
            "TextAppears" => WatchMode.TextAppears,
            "AnyChange" => WatchMode.AnyChange,
            _ => WatchMode.Progress
        };
        var targetWord = WatchTargetWordBox?.Text?.Trim();
        if (watchMode == WatchMode.TextAppears && string.IsNullOrWhiteSpace(targetWord))
        {
            watchMode = WatchMode.Progress;
        }

        var selector = new RegionSelectorWindow("Watch This — draw a box around a progress bar or status", async rect =>
        {
            var attached = ScreenCaptureAndOcrService.AttachToWindowAtScreenRect(rect.X, rect.Y, rect.Width, rect.Height, _interop.Handle);
            if (attached is null)
            {
                PublishToast("Watch This", "Could not attach to a window under that box.");
                return;
            }

            // Honor configured watch.stuck_minutes, watch.play_sound, and watch.open_window (WAT-8)
            int stuckMins = await _services.Settings.GetIntAsync("watch.stuck_minutes", 3);
            bool playSound = await _services.Settings.GetBoolAsync("watch.play_sound", true);
            bool openWindow = await _services.Settings.GetBoolAsync("watch.open_window", false);
            var (_, msg, _) = _services.Watch.StartWatch(
                attached,
                watchMode,
                targetText: targetWord,
                stuckThreshold: TimeSpan.FromMinutes(Math.Clamp(stuckMins, 1, 60)),
                playSoundOnFinish: playSound,
                bringToFrontOnFinish: openWindow);
            PublishToast("Watch This", msg);
            UpdateRestingClockAndDots();
        });
        selector.Activate();
    }

    public void LaunchScreenshotSelection()
    {
        var selector = new RegionSelectorWindow("Screenshot — draw a box around a table, event, error, or text", async rect =>
        {
            var png = await ScreenCaptureAndOcrService.CaptureScreenRectAsPngAsync(rect.X, rect.Y, rect.Width, rect.Height);
            if (png is null)
            {
                PublishToast("Screenshot", "Could not capture selected area.");
                return;
            }

            if (!_services.HasApiKey)
            {
                PublishToast("Screenshot", "Add an AI key in Settings to analyze screenshots.");
                return;
            }

            PublishToast("Screenshot", "Analyzing capture with AI…");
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
                var result = await _services.Ai.AnalyzeScreenshotAsync(png, ct: toolCts.Token);
                _lastScreenshotResult = result;
                DispatcherQueue.TryEnqueue(() =>
                {
                    _services.StateMachine.OpenPanel();
                    SwitchPanelTab("AI");
                    RenderScreenshotResult(result);
                });
            }
            catch (Exception ex)
            {
                PublishToast("Screenshot", ClaudeProvider.MapFriendlyError(ex));
            }
        });
        selector.Activate();
    }

    private void RenderScreenshotResult(ScreenshotResult res)
    {
        ScreenshotStatusText.Text = $"[{res.Category.ToUpperInvariant()}] {res.Summary}" +
            (res.UnclearFields.Count > 0 ? $"\nUnclear: {string.Join(", ", res.UnclearFields)}" : string.Empty);

        ScreenshotActionsPanel.Children.Clear();

        if (!string.IsNullOrWhiteSpace(res.CsvData))
        {
            var csvBtn = new Button { Content = "Save CSV", Style = (Style)Application.Current.Resources["PillActionButtonStyle"] };
            csvBtn.Click += async (_, _) =>
            {
                try
                {
                    var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), $"capture-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
                    await File.WriteAllTextAsync(path, res.CsvData, Encoding.UTF8);
                    WindowsShellHelper.RevealInExplorer(path);
                }
                catch (Exception ex)
                {
                    _services.Logger.Error("Screenshot", "csv_save_failed", ex);
                    PublishToast("Screenshot", "Could not save CSV file.");
                }
            };
            var copyCsv = new Button { Content = "Copy table", Style = (Style)Application.Current.Resources["PillActionButtonStyle"] };
            copyCsv.Click += (_, _) => ClipboardPrivacyReader.TrySetUnicodeText(_interop.Handle, res.CsvData);
            ScreenshotActionsPanel.Children.Add(csvBtn);
            ScreenshotActionsPanel.Children.Add(copyCsv);
        }

        if (string.Equals(res.Category, "event", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(res.EventTitle))
        {
            var icsBtn = new Button { Content = "Open .ics calendar", Style = (Style)Application.Current.Resources["PillActionButtonStyle"] };
            icsBtn.Click += async (_, _) =>
            {
                try
                {
                    var ics = AiService.BuildIcsCalendar(res);
                    Directory.CreateDirectory(_services.Database.TempExportsDirectory);
                    var path = Path.Combine(_services.Database.TempExportsDirectory, $"islewatch-event-{Guid.NewGuid():N}.ics");
                    await File.WriteAllTextAsync(path, ics, Encoding.UTF8);
                    WindowsShellHelper.OpenFileOrFolder(path);
                }
                catch (Exception ex)
                {
                    _services.Logger.Error("Screenshot", "ics_save_failed", ex);
                    PublishToast("Screenshot", "Could not open calendar event.");
                }
            };
            ScreenshotActionsPanel.Children.Add(icsBtn);
        }

        if (!string.IsNullOrWhiteSpace(res.ExtractedText))
        {
            var copyTxt = new Button { Content = "Copy text", Style = (Style)Application.Current.Resources["PillActionButtonStyle"] };
            copyTxt.Click += (_, _) => ClipboardPrivacyReader.TrySetUnicodeText(_interop.Handle, res.ExtractedText);
            ScreenshotActionsPanel.Children.Add(copyTxt);
        }
    }

    private async Task<IReadOnlyList<string>> LoadWritingSamplesAsync(CancellationToken ct = default)
    {
        var samples = new List<string>();
        for (int i = 1; i <= 5; i++)
        {
            var s = await _services.Settings.GetAsync($"ai.tone_sample_{i}", ct);
            if (!string.IsNullOrWhiteSpace(s)) samples.Add(s);
        }
        return samples;
    }

    public void PublishToast(string source, string message)
    {
        _services.Publish(new IslandEvent(
            Id: $"toast:{Guid.NewGuid():N}",
            Source: source,
            Priority: EventPriority.UserRequestedResult,
            ShowFor: TimeSpan.FromSeconds(3),
            Payload: message,
            At: DateTimeOffset.UtcNow));
    }
}
