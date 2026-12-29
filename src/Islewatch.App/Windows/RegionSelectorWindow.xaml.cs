using Islewatch.Windows.Interop;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;
using WinUIEx;
using WinUIEx.Messaging;

namespace Islewatch.App.Windows;

/// <summary>
/// Hardware-translucent full-screen area-selection overlay for Watch This (PRD §6.6) and Screenshot (PRD §6.8).
/// Catches Escape at both Win32 WM_KEYDOWN and XAML levels, plus right-click to cancel.
/// </summary>
public sealed partial class RegionSelectorWindow : Window
{
    private const nuint VkEscape = 0x1B;

    private readonly Func<RectInt32, Task> _onSelected;
    private readonly MonitorBounds _monitor;
    private readonly WindowMessageMonitor _msgMonitor;
    private bool _dragging;
    private bool _closed;
    private Point _startDip;

    public RegionSelectorWindow(string instruction, Func<RectInt32, Task> onSelected)
    {
        _onSelected = onSelected;
        InitializeComponent();

        InstructionText.Text = $"{instruction}  ·  Esc to cancel";
        AppWindow.IsShownInSwitchers = false;

        if (AppWindow.Presenter is OverlappedPresenter p)
        {
            p.SetBorderAndTitleBar(false, false);
            p.IsAlwaysOnTop = true;
            p.IsResizable = false;
        }

        _monitor = MonitorService.ResolveTargetMonitor(MonitorSelectionMode.FollowMouse);
        AppWindow.MoveAndResize(new RectInt32(_monitor.LeftPx, _monitor.TopPx, _monitor.WidthPx, _monitor.HeightPx));

        var hwnd = this.GetWindowHandle();
        OverlayWindowInterop.ConfigureAsDimmedOverlay(hwnd, alpha: 115);

        _msgMonitor = new WindowMessageMonitor(this);
        _msgMonitor.WindowMessageReceived += OnWindowMessage;

        Activated += (_, _) => SelectorGrid.Focus(FocusState.Programmatic);
        Closed += (_, _) =>
        {
            _closed = true;
            _msgMonitor.Dispose();
        };
    }

    public RegionSelectorWindow(string instruction, Action<RectInt32> onSelected)
        : this(instruction, rect => { onSelected(rect); return Task.CompletedTask; })
    {
    }

    private void OnWindowMessage(object? sender, WindowMessageEventArgs e)
    {
        if (e.Message.MessageId == OverlayWindowInterop.WmKeyDown && e.Message.WParam == VkEscape)
        {
            e.Handled = true;
            CancelAndClose();
        }
    }

    private void CancelAndClose()
    {
        if (_closed) return;
        _closed = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            try { AppWindow.Hide(); Close(); } catch { }
        });
    }

    private void SelectorGrid_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(SelectorGrid);
        if (pt.Properties.IsRightButtonPressed)
        {
            CancelAndClose();
            return;
        }

        _dragging = true;
        _startDip = pt.Position;
        SelectorGrid.CapturePointer(e.Pointer);
        SelectionRect.Visibility = Visibility.Visible;
        UpdateSelectionVisual(_startDip, _startDip);
    }

    private void SelectorGrid_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        UpdateSelectionVisual(_startDip, e.GetCurrentPoint(SelectorGrid).Position);
    }

    private void SelectorGrid_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _dragging = false;
        SelectionRect.Visibility = Visibility.Collapsed;
    }

    private async void SelectorGrid_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        SelectorGrid.ReleasePointerCapture(e.Pointer);

        var endDip = e.GetCurrentPoint(SelectorGrid).Position;
        double scale = SelectorGrid.XamlRoot?.RasterizationScale ?? _monitor.DpiScale;

        int left = _monitor.LeftPx + (int)Math.Round(Math.Min(_startDip.X, endDip.X) * scale);
        int top = _monitor.TopPx + (int)Math.Round(Math.Min(_startDip.Y, endDip.Y) * scale);
        int width = (int)Math.Round(Math.Abs(endDip.X - _startDip.X) * scale);
        int height = (int)Math.Round(Math.Abs(endDip.Y - _startDip.Y) * scale);

        // Fix #2: Hide & close BEFORE capturing so DWM removes the dimmed overlay (2-3 VSync frames)
        _closed = true;
        AppWindow.Hide();
        Close();

        if (width >= 12 && height >= 12)
        {
            try
            {
                await Task.Delay(80);
                await _onSelected(new RectInt32(left, top, width, height));
            }
            catch { /* isolate callback faults */ }
        }
    }

    private void SelectorGrid_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            CancelAndClose();
        }
    }

    private void Escape_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        CancelAndClose();
    }

    private void UpdateSelectionVisual(Point a, Point b)
    {
        Canvas.SetLeft(SelectionRect, Math.Min(a.X, b.X));
        Canvas.SetTop(SelectionRect, Math.Min(a.Y, b.Y));
        SelectionRect.Width = Math.Max(2, Math.Abs(b.X - a.X));
        SelectionRect.Height = Math.Max(2, Math.Abs(b.Y - a.Y));
    }
}
