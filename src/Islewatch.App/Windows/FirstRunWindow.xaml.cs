using Islewatch.App.Services;
using Islewatch.Windows.Interop;
using Islewatch.Windows.Shell;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;

namespace Islewatch.App.Windows;

/// <summary>
/// 6-screen skippable First Run tour (PRD §6.10): reaches a working island in under 60s.
/// </summary>
public sealed partial class FirstRunWindow : Window
{
    private readonly AppServices _services;
    private readonly IslandWindow _island;
    private int _step;
    private DispatcherQueueTimer? _demoBarTimer;

    public FirstRunWindow(AppServices services, IslandWindow island)
    {
        _services = services;
        _island = island;
        InitializeComponent();
        var mon = MonitorService.ResolveTargetMonitor(MonitorSelectionMode.Primary);
        int wPx = (int)Math.Round(620 * mon.DpiScale);
        int hPx = (int)Math.Round(450 * mon.DpiScale);
        int xPx = mon.WorkLeftPx + Math.Max(0, (mon.WorkWidthPx - wPx) / 2);
        int yPx = mon.WorkTopPx + Math.Max(0, (mon.WorkHeightPx - hPx) / 2);
        AppWindow.MoveAndResize(new RectInt32(xPx, yPx, wPx, hPx));
        Closed += (_, _) => _demoBarTimer?.Stop(); // Medium #14: never leak timer if closed via title-bar X
        RenderStep();
    }

    private void RenderStep()
    {
        _demoBarTimer?.Stop();
        StepCounterText.Text = $"Step {_step + 1} of 6";
        BackBtn.IsEnabled = _step > 0;
        NextBtn.Content = _step == 5 ? "Finish" : "Next";
        StepInteractivePanel.Children.Clear();

        switch (_step)
        {
            case 0:
                HeadlineText.Text = "Your work, tracked at the top of your screen";
                DescriptionText.Text = "Hover the notch to peek at music, timers and watches. Click it to expand. Every pixel outside the notch passes clicks straight through.";
                var demoBtn = new Button { Content = "Demonstrate notch alert" };
                demoBtn.Click += (_, _) => _island.PublishToast("Islewatch", "Hello from the top of your screen!");
                StepInteractivePanel.Children.Add(demoBtn);
                break;

            case 1:
                bool multiLayout = GlobalHotkeyManager.HasMultipleKeyboardLayouts();
                var mainRes = _island.LastHotkeyResults.FirstOrDefault(r => r.Binding.ActionName == "OpenCommand");
                var activeMain = mainRes?.Binding.DisplayText ?? "Alt+Space";
                HeadlineText.Text = "Choose your main shortcut";
                DescriptionText.Text = !string.IsNullOrEmpty(mainRes?.ConflictMessage)
                    ? $"{mainRes.ConflictMessage} You can change any shortcut in Settings."
                    : multiLayout
                        ? "Multiple keyboard layouts detected — Ctrl+Alt shortcuts are configured by default to avoid switching input languages."
                        : $"Press {activeMain} anytime to search apps, files, notes, math, or ask AI.";
                var testCmd = new Button { Content = $"Test opening Command ({activeMain})" };
                testCmd.Click += (_, _) => _island.OpenCommandPalette();
                StepInteractivePanel.Children.Add(testCmd);
                break;

            case 2:
                HeadlineText.Text = "Show notifications in the notch (optional)";
                DescriptionText.Text = "Allow Windows notification access so incoming messages drop gracefully out of the notch. Everything else works normally without it.";
                var allowBtn = new Button { Content = "Allow notification access" };
                var notifStatus = new TextBlock { FontSize = 12 };
                allowBtn.Click += async (_, _) =>
                {
                    var s = await _services.Messages.RequestAccessAsync();
                    notifStatus.Text = $"Access status: {s}";
                };
                var bannerBtn = new Button { Content = "Open Windows banner settings (avoid duplicate pop-ups)" };
                bannerBtn.Click += (_, _) => WindowsShellHelper.OpenMsSettingsUri("ms-settings:notifications");
                StepInteractivePanel.Children.Add(allowBtn);
                StepInteractivePanel.Children.Add(bannerBtn);
                StepInteractivePanel.Children.Add(notifStatus);
                break;

            case 3:
                HeadlineText.Text = "Add your Anthropic AI key (optional)";
                DescriptionText.Text = "Stored only in Windows Credential Vault. Leave blank to use all local features (Search, Notes, Shelf, Watch This, Smart Copy) offline.";
                var keyBox = new PasswordBox { PlaceholderText = "sk-ant-…", Width = 380, HorizontalAlignment = HorizontalAlignment.Left };
                var testKeyBtn = new Button { Content = "Save & Test key" };
                var keyStatus = new TextBlock { FontSize = 12 };
                testKeyBtn.Click += async (_, _) =>
                {
                    if (!string.IsNullOrWhiteSpace(keyBox.Password))
                    {
                        _services.SaveApiKey(keyBox.Password.Trim());
                        keyBox.Password = string.Empty; // Nit #17: clear password box immediately
                    }
                    keyStatus.Text = "Testing…";
                    var check = await _services.Ai.Provider.CheckKeyAsync(CancellationToken.None);
                    keyStatus.Text = check.Message;
                };
                StepInteractivePanel.Children.Add(keyBox);
                StepInteractivePanel.Children.Add(testKeyBtn);
                StepInteractivePanel.Children.Add(keyStatus);
                break;

            case 4:
                HeadlineText.Text = "Try Watch This on a sample export";
                DescriptionText.Text = "Press Alt+Shift+W and draw a box around the progress bar below — the notch will track it even when covered by other windows.";
                var demoBar = new ProgressBar { Minimum = 0, Maximum = 100, Value = 18, Width = 360, HorizontalAlignment = HorizontalAlignment.Left };
                var demoPct = new TextBlock { Text = "Sample Export: 18%", FontSize = 13 };
                var watchDemoBtn = new Button { Content = "Start Watch This (Alt+Shift+W)" };
                watchDemoBtn.Click += (_, _) => _island.LaunchWatchThisSelection();
                StepInteractivePanel.Children.Add(demoPct);
                StepInteractivePanel.Children.Add(demoBar);
                StepInteractivePanel.Children.Add(watchDemoBtn);

                _demoBarTimer = DispatcherQueue.CreateTimer();
                _demoBarTimer.Interval = TimeSpan.FromMilliseconds(700);
                _demoBarTimer.Tick += (_, _) =>
                {
                    demoBar.Value = demoBar.Value >= 100 ? 15 : demoBar.Value + 5;
                    demoPct.Text = $"Sample Export: {demoBar.Value:0}%";
                };
                _demoBarTimer.Start();
                break;

            case 5:
                HeadlineText.Text = "Drop files onto the notch to hold them";
                DescriptionText.Text = "Drag any file onto the notch to hold it on your File Shelf, attach it to a Note, copy its path, or ask AI about it. Removing it never deletes the original file.";
                var createSampleBtn = new Button { Content = "Add a sample file to the Shelf" };
                var shelfMsg = new TextBlock { FontSize = 12 };
                createSampleBtn.Click += async (_, _) =>
                {
                    var samplePath = Path.Combine(Path.GetTempPath(), "Islewatch-Sample.txt");
                    await File.WriteAllTextAsync(samplePath, "Welcome to Islewatch File Shelf!\nDrag me out into any folder or app.");
                    await _services.Shelf.HoldDiskPathAsync(samplePath);
                    shelfMsg.Text = "Added Islewatch-Sample.txt to Shelf — click the notch and open the Shelf tab to drag it out.";
                };
                StepInteractivePanel.Children.Add(createSampleBtn);
                StepInteractivePanel.Children.Add(shelfMsg);
                break;
        }
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_step > 0) { _step--; RenderStep(); }
    }

    private async void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_step < 5)
        {
            _step++;
            RenderStep();
        }
        else
        {
            await CompleteAndCloseAsync();
        }
    }

    private async void SkipAll_Click(object sender, RoutedEventArgs e) => await CompleteAndCloseAsync();

    private async Task CompleteAndCloseAsync()
    {
        _demoBarTimer?.Stop();
        await _services.Settings.SetAsync("app.first_run_done", "true");
        Close();
    }
}
