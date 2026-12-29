using System.Globalization;
using Islewatch.App.Services;
using Islewatch.Storage.Repositories;
using Islewatch.Windows.Interop;
using Islewatch.Windows.Shell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Graphics;

namespace Islewatch.App.Windows;

/// <summary>
/// Full 10-page Settings &amp; Privacy window matching PRD §10.2 &amp; SEC-8.
/// </summary>
public sealed partial class SettingsWindow : Window
{
    private readonly AppServices _services;
    private readonly IslandWindow _island;
    private bool _loading = true;

    public SettingsWindow(AppServices services, IslandWindow island)
    {
        _services = services;
        _island = island;
        InitializeComponent();
        var mon = MonitorService.ResolveTargetMonitor(MonitorSelectionMode.Primary);
        int wPx = (int)Math.Round(840 * mon.DpiScale);
        int hPx = (int)Math.Round(600 * mon.DpiScale);
        int xPx = mon.WorkLeftPx + Math.Max(0, (mon.WorkWidthPx - wPx) / 2);
        int yPx = mon.WorkTopPx + Math.Max(0, (mon.WorkHeightPx - hPx) / 2);
        AppWindow.MoveAndResize(new RectInt32(xPx, yPx, wPx, hPx));
        _ = LoadStateAsync();
    }

    private async Task LoadStateAsync()
    {
        _loading = true;

        StartWithWindowsToggle.IsOn = await WindowsShellHelper.IsStartupEnabledAsync();
        HideFullScreenToggle.IsOn = await _services.Settings.GetBoolAsync("general.hide_fullscreen", true);
        SongAlertsToggle.IsOn = _services.Media.ShowSongChangeAlerts;
        var opStr = await _services.Settings.GetAsync("look.panel_opacity");
        PanelOpacitySlider.Value = double.TryParse(opStr, CultureInfo.InvariantCulture, out var op) ? Math.Clamp(op * 100.0, 55, 100) : 88;
        DynamicAccentToggle.IsOn = await _services.Settings.GetBoolAsync("look.dynamic_accent", true);
        ReduceMotionToggle.IsOn = await _services.Settings.GetBoolAsync("look.reduce_motion", false);

        SettingsHideTextToggle.IsOn = _services.Messages.HideMessageText;
        SmartCopyMasterToggle.IsOn = _services.SmartCopy.Engine.IsEnabled;
        WatchStuckMinutesBox.Value = await _services.Settings.GetIntAsync("watch.stuck_minutes", 3);
        WatchPlaySoundToggle.IsOn = await _services.Settings.GetBoolAsync("watch.play_sound", true);
        WatchBringFrontToggle.IsOn = await _services.Settings.GetBoolAsync("watch.open_window", false);
        ShelfClearDaysBox.Value = await _services.Settings.GetIntAsync("shelf.clear_days", 7);

        long savedBytes = await Task.Run(() => ComputeDirectorySizeBytes(_services.Database.SavedCopiesDirectory));
        SavedCopiesPathText.Text = $"Saved copies folder: {_services.Database.SavedCopiesDirectory} ({savedBytes / 1024.0:F1} KB)";

        var monMode = await _services.Settings.GetAsync("general.monitor_mode") ?? "Primary";
        var savedFixedMon = await _services.Settings.GetAsync("general.fixed_monitor");
        PopulateFixedMonitors(savedFixedMon);
        MonitorModeCombo.SelectedIndex = monMode switch { "FollowMouse" => 1, "Fixed" => 2, _ => 0 };
        FixedMonitorCombo.Visibility = monMode == "Fixed" ? Visibility.Visible : Visibility.Collapsed;

        SettingsNotifStatusText.Text = $"Current Windows access: {_services.Messages.AccessState}";

        var cost = await _services.GetMonthlyEstimatedCostUsdAsync();
        MonthlyCostText.Text = $"Estimated AI spend this month: ${cost:F4} USD";
        ApiKeyStatusText.Text = _services.HasApiKey ? "Key saved in Windows Credential Vault." : "No AI key configured.";
        TranslateLangBox.Text = await _services.Settings.GetAsync("ai.translate_language") ?? "English";
        ToneSample1Box.Text = await _services.Settings.GetAsync("ai.tone_sample_1") ?? string.Empty;
        ToneSample2Box.Text = await _services.Settings.GetAsync("ai.tone_sample_2") ?? string.Empty;
        ToneSample3Box.Text = await _services.Settings.GetAsync("ai.tone_sample_3") ?? string.Empty;
        ToneSample4Box.Text = await _services.Settings.GetAsync("ai.tone_sample_4") ?? string.Empty;
        ToneSample5Box.Text = await _services.Settings.GetAsync("ai.tone_sample_5") ?? string.Empty;

        PopulateShortcuts();
        PopulateSmartCopyTypes();
        await PopulateAppRulesAsync();
        await PopulateBinAsync();

        _loading = false;
    }

    private static long ComputeDirectorySizeBytes(string path)
    {
        if (!Directory.Exists(path)) return 0;
        try
        {
            return Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
                .Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } });
        }
        catch { return 0; }
    }

    private void SectionNavList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PageGeneral is null || SectionNavList.SelectedItem is not ListViewItem { Tag: string tag }) return;
        PageGeneral.Visibility = tag == "General" ? Visibility.Visible : Visibility.Collapsed;
        PageShortcuts.Visibility = tag == "Shortcuts" ? Visibility.Visible : Visibility.Collapsed;
        PageLook.Visibility = tag == "Look" ? Visibility.Visible : Visibility.Collapsed;
        PageMessages.Visibility = tag == "Messages" ? Visibility.Visible : Visibility.Collapsed;
        PageSmartCopy.Visibility = tag == "SmartCopy" ? Visibility.Visible : Visibility.Collapsed;
        PageWatch.Visibility = tag == "Watch" ? Visibility.Visible : Visibility.Collapsed;
        PageNotes.Visibility = tag == "Notes" ? Visibility.Visible : Visibility.Collapsed;
        PageShelf.Visibility = tag == "Shelf" ? Visibility.Visible : Visibility.Collapsed;
        PageAi.Visibility = tag == "AI" ? Visibility.Visible : Visibility.Collapsed;
        PagePrivacy.Visibility = tag == "Privacy" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PopulateShortcuts()
    {
        ShortcutRowsPanel.Children.Clear();
        foreach (var res in _island.LastHotkeyResults)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new TextBlock { Text = res.Binding.ActionName, Width = 170, VerticalAlignment = VerticalAlignment.Center });
            var box = new TextBox { Text = res.Binding.DisplayText, Width = 150 };
            var applyBtn = new Button { Content = "Apply" };
            var status = new TextBlock
            {
                Text = res.Succeeded
                    ? (res.ConflictMessage ?? "Active")
                    : (res.ConflictMessage ?? "Conflict"),
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 220
            };

            var binding = res.Binding;
            applyBtn.Click += async (_, _) =>
            {
                if (!GlobalHotkeyManager.TryParseShortcut(box.Text, binding.Id, binding.ActionName, out var updated) || updated is null)
                {
                    status.Text = "Use e.g. Alt+Space or Ctrl+Alt+K";
                    return;
                }
                var reg = _island.Hotkeys.Register(updated);
                status.Text = reg.Succeeded ? "Active" : (reg.ConflictMessage ?? "Conflict");
                if (reg.Succeeded)
                {
                    _island.UpdateHotkeyResult(reg);
                    await _services.Settings.SetAsync($"shortcut.{binding.ActionName}", updated.DisplayText);
                }
            };

            row.Children.Add(box);
            row.Children.Add(applyBtn);
            row.Children.Add(status);
            ShortcutRowsPanel.Children.Add(row);
        }
    }

    private void PopulateSmartCopyTypes()
    {
        SmartCopyTypesPanel.Children.Clear();
        foreach (var type in _services.SmartCopy.Engine.RuleTypes)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var toggle = new ToggleSwitch
            {
                Header = type,
                IsOn = _services.SmartCopy.Engine.IsTypeEnabled(type),
                Width = 180
            };
            var captured = type;
            toggle.Toggled += async (_, _) =>
            {
                _services.SmartCopy.Engine.SetTypeEnabled(captured, toggle.IsOn);
                await _services.Settings.SetAsync($"smartcopy.type.{captured}", toggle.IsOn.ToString());
            };
            row.Children.Add(toggle);

            if (_services.SmartCopy.Engine.IsDemotedToDotOnly(type))
            {
                var restoreBtn = new Button { Content = "Restore from quiet dot" };
                restoreBtn.Click += (_, _) =>
                {
                    _services.SmartCopy.Engine.RestoreType(captured);
                    PopulateSmartCopyTypes();
                };
                row.Children.Add(restoreBtn);
            }

            SmartCopyTypesPanel.Children.Add(row);
        }
    }

    private async Task PopulateAppRulesAsync()
    {
        var rules = await _services.Settings.ListAppRulesAsync();

        MessageAppRulesPanel.Children.Clear();
        foreach (var r in rules)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new TextBlock { Text = $"{r.AppId} → {r.MessagesMode}", Width = 280, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 });
            var resetBtn = new Button { Content = "Reset to Show" };
            var capturedId = r.AppId;
            resetBtn.Click += async (_, _) =>
            {
                await _services.Messages.SetAppModeAsync(capturedId, "show");
                await PopulateAppRulesAsync();
            };
            row.Children.Add(resetBtn);
            MessageAppRulesPanel.Children.Add(row);
        }

        IgnoredAppsPanel.Children.Clear();
        foreach (var r in rules.Where(x => x.ClipboardIgnored))
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new TextBlock { Text = r.AppId, Width = 220, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 });
            var removeBtn = new Button { Content = "Remove" };
            var captured = r;
            removeBtn.Click += async (_, _) =>
            {
                await _services.Settings.UpsertAppRuleAsync(captured with { ClipboardIgnored = false });
                _island.ClipboardReader.SetIgnoredProcess(captured.AppId, false);
                await PopulateAppRulesAsync();
            };
            row.Children.Add(removeBtn);
            IgnoredAppsPanel.Children.Add(row);
        }
    }

    private async void AddMessageAppRule_Click(object sender, RoutedEventArgs e)
    {
        var appId = MsgRuleAppBox.Text?.Trim();
        var mode = (MsgRuleModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "show";
        if (string.IsNullOrWhiteSpace(appId)) return;
        await _services.Messages.SetAppModeAsync(appId, mode);
        MsgRuleAppBox.Text = string.Empty;
        await PopulateAppRulesAsync();
    }

    private async void AddIgnoredClipboardApp_Click(object sender, RoutedEventArgs e)
    {
        var proc = IgnoreAppBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(proc)) return;
        var existing = (await _services.Settings.ListAppRulesAsync())
            .FirstOrDefault(r => string.Equals(r.AppId, proc, StringComparison.OrdinalIgnoreCase));
        await _services.Settings.UpsertAppRuleAsync(new AppRuleRecord(proc, existing?.MessagesMode ?? "show", ClipboardIgnored: true));
        _island.ClipboardReader.SetIgnoredProcess(proc, true);
        IgnoreAppBox.Text = string.Empty;
        await PopulateAppRulesAsync();
    }

    private async Task PopulateBinAsync()
    {
        var deleted = await _services.Notes.ListBinAsync();
        BinNotesPanel.Children.Clear();
        if (deleted.Count == 0)
        {
            BinNotesPanel.Children.Add(new TextBlock { Text = "Bin is empty.", FontSize = 12 });
            return;
        }
        foreach (var n in deleted)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(n.Title) ? "Untitled note" : n.Title, Width = 260, VerticalAlignment = VerticalAlignment.Center });
            var restore = new Button { Content = "Restore" };
            var id = n.Id;
            restore.Click += async (_, _) =>
            {
                await _services.Notes.RestoreAsync(id);
                await PopulateBinAsync();
            };
            row.Children.Add(restore);
            BinNotesPanel.Children.Add(row);
        }
    }

    private async void StartWithWindowsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var (_, msg) = await WindowsShellHelper.SetStartupEnabledAsync(StartWithWindowsToggle.IsOn);
        StartupStatusText.Text = msg;
    }

    private void PopulateFixedMonitors(string? savedDeviceName)
    {
        FixedMonitorCombo.Items.Clear();
        var monitors = MonitorService.GetMonitors();
        int selectedIdx = 0;
        for (int i = 0; i < monitors.Count; i++)
        {
            var m = monitors[i];
            var label = $"Monitor {i + 1} ({m.WidthPx}×{m.HeightPx}){(m.IsPrimary ? " — Main" : "")}";
            FixedMonitorCombo.Items.Add(new ComboBoxItem { Content = label, Tag = m.DeviceName });
            if (!string.IsNullOrWhiteSpace(savedDeviceName) &&
                string.Equals(m.DeviceName, savedDeviceName, StringComparison.OrdinalIgnoreCase))
            {
                selectedIdx = i;
            }
        }
        if (FixedMonitorCombo.Items.Count > 0)
        {
            FixedMonitorCombo.SelectedIndex = selectedIdx;
        }
    }

    private async void MonitorModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || MonitorModeCombo.SelectedItem is not ComboBoxItem { Tag: string mode }) return;
        FixedMonitorCombo.Visibility = mode == "Fixed" ? Visibility.Visible : Visibility.Collapsed;
        var fixedDev = (FixedMonitorCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        await _services.Settings.SetAsync("general.monitor_mode", mode);
        if (mode == "Fixed" && !string.IsNullOrWhiteSpace(fixedDev))
        {
            await _services.Settings.SetAsync("general.fixed_monitor", fixedDev);
        }
        _island.ApplyDisplayPreferences(mode, fixedDev, HideFullScreenToggle.IsOn);
    }

    private async void FixedMonitorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || FixedMonitorCombo.SelectedItem is not ComboBoxItem { Tag: string dev }) return;
        await _services.Settings.SetAsync("general.fixed_monitor", dev);
        var modeTag = (MonitorModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Primary";
        _island.ApplyDisplayPreferences(modeTag, dev, HideFullScreenToggle.IsOn);
    }

    private async void HideFullScreenToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        await _services.Settings.SetAsync("general.hide_fullscreen", HideFullScreenToggle.IsOn.ToString());
        var modeTag = (MonitorModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Primary";
        var fixedDev = (FixedMonitorCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        _island.ApplyDisplayPreferences(modeTag, fixedDev, HideFullScreenToggle.IsOn);
    }

    private async void SongAlertsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _services.Media.ShowSongChangeAlerts = SongAlertsToggle.IsOn;
        await _services.Settings.SetAsync("media.song_alerts", SongAlertsToggle.IsOn.ToString());
    }

    private async void LookPref_Changed(object sender, RangeBaseValueChangedEventArgs e) => await SaveAndApplyLookAsync();
    private async void LookToggle_Changed(object sender, RoutedEventArgs e) => await SaveAndApplyLookAsync();

    private async Task SaveAndApplyLookAsync()
    {
        if (_loading) return;
        double opacity = Math.Clamp(PanelOpacitySlider.Value / 100.0, 0.55, 1.0);
        await _services.Settings.SetAsync("look.panel_opacity", opacity.ToString("F2", CultureInfo.InvariantCulture));
        await _services.Settings.SetAsync("look.dynamic_accent", DynamicAccentToggle.IsOn.ToString());
        await _services.Settings.SetAsync("look.reduce_motion", ReduceMotionToggle.IsOn.ToString());
        _island.ApplyLookPreferences(opacity, DynamicAccentToggle.IsOn, ReduceMotionToggle.IsOn);
    }

    private async void RequestNotifAccess_Click(object sender, RoutedEventArgs e)
    {
        var state = await _services.Messages.RequestAccessAsync();
        SettingsNotifStatusText.Text = $"Current Windows access: {state}";
    }

    private void OpenNotifSettings_Click(object sender, RoutedEventArgs e) =>
        WindowsShellHelper.OpenMsSettingsUri("ms-settings:notifications");

    private async void SettingsHideTextToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _services.Messages.HideMessageText = SettingsHideTextToggle.IsOn;
        await _services.Settings.SetAsync("messages.hide_text", SettingsHideTextToggle.IsOn.ToString());
    }

    private async void SmartCopyMasterToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _services.SmartCopy.Engine.IsEnabled = SmartCopyMasterToggle.IsOn;
        await _services.Settings.SetAsync("smartcopy.enabled", SmartCopyMasterToggle.IsOn.ToString());
    }

    private async void WatchStuckMinutesBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading || double.IsNaN(args.NewValue)) return;
        await _services.Settings.SetAsync("watch.stuck_minutes", ((int)args.NewValue).ToString(CultureInfo.InvariantCulture));
    }

    private async void WatchFinishPref_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        await _services.Settings.SetAsync("watch.play_sound", WatchPlaySoundToggle.IsOn.ToString());
        await _services.Settings.SetAsync("watch.open_window", WatchBringFrontToggle.IsOn.ToString());
    }

    private async void ShelfClearDaysBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading || double.IsNaN(args.NewValue)) return;
        await _services.Settings.SetAsync("shelf.clear_days", ((int)args.NewValue).ToString(CultureInfo.InvariantCulture));
    }

    private async void ExportAllNotes_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), $"IslewatchNotes-{DateTime.Now:yyyyMMdd}");
            int count = await _services.Notes.ExportAllNotesAsync(dir);
            _island.PublishToast("Notes Exported", $"Exported {count} notes.");
            WindowsShellHelper.OpenFileOrFolder(dir);
        }
        catch (Exception ex)
        {
            _services.Logger.Error("Settings", "export_notes_failed", ex);
            _island.PublishToast("Notes", "Could not export notes.");
        }
    }

    private async void SaveAndTestKey_Click(object sender, RoutedEventArgs e)
    {
        var raw = ApiKeyBox.Password?.Trim();
        if (!string.IsNullOrEmpty(raw))
        {
            _services.SaveApiKey(raw);
            ApiKeyBox.Password = string.Empty;
        }

        ApiKeyStatusText.Text = "Testing key against Anthropic…";
        var check = await _services.Ai.Provider.CheckKeyAsync(CancellationToken.None);
        ApiKeyStatusText.Text = check.Message;
    }

    private void RemoveKey_Click(object sender, RoutedEventArgs e)
    {
        _services.RemoveApiKey();
        ApiKeyStatusText.Text = "Key removed from Windows Credential Vault.";
    }

    private async void SaveAiPrefs_Click(object sender, RoutedEventArgs e)
    {
        await _services.Settings.SetAsync("ai.translate_language", TranslateLangBox.Text?.Trim() ?? "English");
        await _services.Settings.SetAsync("ai.tone_sample_1", ToneSample1Box.Text ?? string.Empty);
        await _services.Settings.SetAsync("ai.tone_sample_2", ToneSample2Box.Text ?? string.Empty);
        await _services.Settings.SetAsync("ai.tone_sample_3", ToneSample3Box.Text ?? string.Empty);
        await _services.Settings.SetAsync("ai.tone_sample_4", ToneSample4Box.Text ?? string.Empty);
        await _services.Settings.SetAsync("ai.tone_sample_5", ToneSample5Box.Text ?? string.Empty);
        ApiKeyStatusText.Text = "AI preferences saved.";
    }

    private void ExportLogs_Click(object sender, RoutedEventArgs e)
    {
        WindowsShellHelper.RevealInExplorer(_services.Logger.LogFilePath);
    }

    private async void DeleteEverything_Click(object sender, RoutedEventArgs e)
    {
        // SEC-8: Offer to export notes first; never touch original user files
        var dialog = new ContentDialog
        {
            Title = "Delete all Islewatch data?",
            Content = "This deletes your database, sticky notes, backups, saved copies, logs, and API key from this PC. Original files held on the shelf are never touched.",
            PrimaryButtonText = "Export notes first & Delete",
            SecondaryButtonText = "Delete without exporting",
            CloseButtonText = "Cancel",
            XamlRoot = Content.XamlRoot
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.None) return;

        try
        {
            if (result == ContentDialogResult.Primary)
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), $"IslewatchNotes-Backup-{DateTime.Now:yyyyMMdd-HHmmss}");
                await _services.Notes.ExportAllNotesAsync(dir);
            }

            // High #10: Close pinned windows, stop watches, erase off UI thread, and re-seed templates
            _island.ResetTransientUiAfterErase();
            _services.Watch.CancelAll();
            _services.SmartCopy.StopCollectMode();
            _services.EventQueue.ClearAll();

            await Task.Run(() => _services.DataEraser.DeleteEverything(_services.LogsDirectory));
            _services.RefreshApiKeyPresence();
            await _services.Database.InitializeAsync();
            await _services.Notes.InitializeAsync();
            PrivacyActionStatusText.Text = "All local Islewatch data and API keys have been deleted.";
        }
        catch (Exception ex)
        {
            _services.Logger.Error("Settings", "delete_everything_failed", ex);
            PrivacyActionStatusText.Text = "Could not delete all data. Close any open exported files and try again.";
        }
    }
}
