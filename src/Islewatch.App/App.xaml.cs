using Islewatch.App.Services;
using Islewatch.App.Windows;
using Islewatch.Windows.Interop;
using Microsoft.UI.Xaml;

namespace Islewatch.App;

public partial class App : Application
{
    private SingleInstanceManager? _singleInstance;
    private AppServices? _services;
    private IslandWindow? _islandWindow;

    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledException;
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            // SHL-9: Single-instance enforcement. Second launch opens Command in the first copy.
            _singleInstance = new SingleInstanceManager();
            if (!_singleInstance.IsPrimaryInstance)
            {
                SingleInstanceManager.NotifyPrimaryInstance();
                Exit();
                return;
            }

            _services = new AppServices();
            await _services.InitializeAsync();

            _islandWindow = new IslandWindow(_services);

            _singleInstance.SecondInstanceActivated += () =>
            {
                _islandWindow.DispatcherQueue.TryEnqueue(() => _islandWindow.OpenCommandPalette());
            };
            _singleInstance.StartListening();

            // Launch without stealing focus (SHL-4)
            _islandWindow.ShowOverlayWithoutActivating();

            // PRD §6.10: Show skippable 6-screen First Run tour on first launch
            var completedFirstRun = await _services.Settings.GetBoolAsync("app.first_run_done", false);
            if (!completedFirstRun)
            {
                var firstRun = new FirstRunWindow(_services, _islandWindow);
                firstRun.Activate();
            }
        }
        catch (Exception ex)
        {
            _services?.Logger.Error("App", "launch_failed", ex);
            throw;
        }
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        // REL-1: Log error code only (never user text, SEC-6) and keep shell alive when recoverable
        _services?.Logger.Error("App", "unhandled_ui_exception", e.Exception);
        e.Handled = true;
    }

    public async Task ShutdownGracefullyAsync()
    {
        try
        {
            _islandWindow?.PrepareForShutdown();
            try { _islandWindow?.Close(); } catch { }

            if (_services is not null)
            {
                var disposeTask = _services.DisposeAsync().AsTask();
                await Task.WhenAny(disposeTask, Task.Delay(800));
            }
            _singleInstance?.Dispose();
        }
        finally
        {
            Exit();
            Environment.Exit(0);
        }
    }
}
