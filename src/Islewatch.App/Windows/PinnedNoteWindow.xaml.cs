using Islewatch.App.Services;
using Islewatch.Core.Notes;
using Islewatch.Windows.Interop;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI;
using WinUIEx;

namespace Islewatch.App.Windows;

/// <summary>
/// Standalone lightweight desktop pinned note window (NOTE-3, NOTE-4, NOTE-5, NOTE-9, DEV-3, PERF-10).
/// Hidden from Alt+Tab, persists monitor/position/collapse/on-top across restarts, autosaves within 1s.
/// </summary>
public sealed partial class PinnedNoteWindow : Window
{
    private readonly AppServices _services;
    private readonly bool _persistPin;
    private NoteRecord _note;
    private NotePinRecord _pin;
    private readonly nint _hwnd;
    private CancellationTokenSource? _autosaveCts;
    private CancellationTokenSource? _pinSaveCts;
    private bool _loading = true;
    private bool _dirty;
    private bool _suppressSaveOnClose;
    private double _expandedHeight;

    public PinnedNoteWindow(AppServices services, NoteRecord note, NotePinRecord pin, bool persistPin = true)
    {
        _services = services;
        _persistPin = persistPin;
        _note = note;
        _pin = pin;
        _expandedHeight = Math.Max(140, pin.Height);

        InitializeComponent();
        _hwnd = this.GetWindowHandle();
        AppWindow.IsShownInSwitchers = false;

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(true, false);
            presenter.IsAlwaysOnTop = pin.OnTop;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
        }

        // Clamp position onto a visible monitor if previous monitor was disconnected (NOTE-4)
        var (cx, cy, mon) = MonitorService.ClampNotePosition(pin.Monitor, pin.X, pin.Y, pin.Width, pin.Height);
        _pin = pin with { Monitor = mon, X = cx, Y = cy };

        AppWindow.MoveAndResize(new RectInt32(
            (int)Math.Round(cx),
            (int)Math.Round(cy),
            (int)Math.Round(Math.Max(220, pin.Width)),
            (int)Math.Round(pin.Collapsed ? 46 : _expandedHeight)));

        ApplyStyleAndContent();
        AppWindow.Changed += AppWindow_Changed;
        Closed += (_, _) =>
        {
            AppWindow.Changed -= AppWindow_Changed;
            var autoCts = _autosaveCts;
            _autosaveCts = null;
            if (autoCts is not null)
            {
                try { autoCts.Cancel(); } catch (ObjectDisposedException) { }
                autoCts.Dispose();
            }
            var pinCts = _pinSaveCts;
            _pinSaveCts = null;
            if (pinCts is not null)
            {
                try { pinCts.Cancel(); } catch (ObjectDisposedException) { }
                pinCts.Dispose();
            }
            if (_suppressSaveOnClose) return;
            // High #8: _note is already updated on every TextChanged so Closed NEVER reads torn-down XAML controls!
            if (_dirty)
            {
                _dirty = false;
                _ = _services.Notes.SaveNoteAsync(_note);
            }
            if (_persistPin)
            {
                _ = _services.Notes.SavePinAsync(_pin);
            }
        };
        _loading = false;
    }

    public void CloseWithoutSaving()
    {
        _suppressSaveOnClose = true;
        Close();
    }

    public void SetVisibilityForScreenShare(bool visible)
    {
        if (visible) AppWindow.Show();
        else AppWindow.Hide();
    }

    public void ApplyUpdatedNote(NoteRecord updated)
    {
        _loading = true;
        _note = updated;
        ApplyStyleAndContent();
        _loading = false;
    }

    private void ApplyStyleAndContent()
    {
        PinTitleBox.Text = _note.Title;
        PinBodyBox.Text = _note.Body;
        PinBodyBox.Visibility = _pin.Collapsed ? Visibility.Collapsed : Visibility.Visible;
        PinBodyBox.FontSize = Math.Clamp(_note.Style.FontSize, 10, 26);
        PinBodyBox.FontFamily = _note.Type == NoteType.Code
            ? new FontFamily("Cascadia Code, Consolas")
            : new FontFamily(_note.Style.FontFamily);
        PinOnTopBtn.Content = _pin.OnTop ? "Pinned" : "Top";

        if (TryParseHex(_note.Style.ColorHex, out var color))
        {
            NoteRootGrid.Background = new SolidColorBrush(color);
        }

        OverlayWindowInterop.SetWindowOpacity(_hwnd, _note.Style.Opacity);
        UpdateSecretBanner(_note.Body);
    }

    private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_loading || (!args.DidPositionChange && !args.DidSizeChange)) return;
        var pos = AppWindow.Position;
        var sz = AppWindow.Size;
        if (!_pin.Collapsed) _expandedHeight = sz.Height;
        _pin = _pin with { X = pos.X, Y = pos.Y, Width = sz.Width, Height = _expandedHeight };

        if (!_persistPin) return;

        // High #9: debounce pin position saves (300ms) instead of writing SQLite at 120 Hz during drags
        var prevPinCts = _pinSaveCts;
        _pinSaveCts = null;
        if (prevPinCts is not null)
        {
            try { prevPinCts.Cancel(); } catch (ObjectDisposedException) { }
            prevPinCts.Dispose();
        }
        var cts = new CancellationTokenSource();
        _pinSaveCts = cts;
        var token = cts.Token;
        var pinSnapshot = _pin;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(300, token).ConfigureAwait(false);
                await _services.Notes.SavePinAsync(pinSnapshot, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        });
    }

    private void Editor_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        _note = _note with { Title = PinTitleBox.Text ?? "", Body = PinBodyBox.Text ?? "" };
        _dirty = true;
        UpdateSecretBanner(_note.Body);

        var prevAutoCts = _autosaveCts;
        _autosaveCts = null;
        if (prevAutoCts is not null)
        {
            try { prevAutoCts.Cancel(); } catch (ObjectDisposedException) { }
            prevAutoCts.Dispose();
        }
        var cts = new CancellationTokenSource();
        _autosaveCts = cts;
        var ct = cts.Token;
        var noteSnapshot = _note;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(450, ct).ConfigureAwait(false);
                await _services.Notes.SaveNoteAsync(noteSnapshot, ct).ConfigureAwait(false);
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (ReferenceEquals(_autosaveCts, cts)) _dirty = false;
                });
            }
            catch (OperationCanceledException) { }
        });
    }

    private void UpdateSecretBanner(string? text)
    {
        var warning = SecretDetector.Inspect(text);
        PinSecretBanner.Visibility = warning is not null ? Visibility.Visible : Visibility.Collapsed;
        PinSecretText.Text = warning?.Message ?? string.Empty;
    }

    private async void ToggleOnTop_Click(object sender, RoutedEventArgs e)
    {
        _pin = _pin with { OnTop = !_pin.OnTop };
        if (AppWindow.Presenter is OverlappedPresenter p) p.IsAlwaysOnTop = _pin.OnTop;
        PinOnTopBtn.Content = _pin.OnTop ? "Pinned" : "Top";
        if (_persistPin) await _services.Notes.SavePinAsync(_pin);
    }

    private async void ToggleCollapse_Click(object sender, RoutedEventArgs e)
    {
        _pin = _pin with { Collapsed = !_pin.Collapsed };
        PinBodyBox.Visibility = _pin.Collapsed ? Visibility.Collapsed : Visibility.Visible;
        var sz = AppWindow.Size;
        AppWindow.Resize(new SizeInt32(sz.Width, _pin.Collapsed ? 48 : (int)Math.Round(_expandedHeight)));
        if (_persistPin) await _services.Notes.SavePinAsync(_pin);
    }

    private void CopyBody_Click(object sender, RoutedEventArgs e)
    {
        ClipboardPrivacyReader.TrySetUnicodeText(_hwnd, PinBodyBox.Text ?? string.Empty);
    }

    private async void Unpin_Click(object sender, RoutedEventArgs e)
    {
        _suppressSaveOnClose = true;
        await _services.Notes.RemovePinAsync(_note.Id);
        Close();
    }

    private static bool TryParseHex(string hex, out Color color)
    {
        color = Color.FromArgb(255, 30, 30, 36);
        var h = hex.TrimStart('#');
        if (h.Length == 6 &&
            byte.TryParse(h[..2], System.Globalization.NumberStyles.HexNumber, null, out var r) &&
            byte.TryParse(h[2..4], System.Globalization.NumberStyles.HexNumber, null, out var g) &&
            byte.TryParse(h[4..6], System.Globalization.NumberStyles.HexNumber, null, out var b))
        {
            color = Color.FromArgb(245, r, g, b);
            return true;
        }
        return false;
    }
}
