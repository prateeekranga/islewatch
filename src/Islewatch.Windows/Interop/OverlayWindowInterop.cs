using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.UI.Controls;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Islewatch.Windows.Interop;

/// <summary>
/// Approach A Win32 overlay interop (PRD §9.2, SHL-1..SHL-5):
/// - Borderless, topmost, non-activating WinUI 3 canvas HWND
/// - Strips Windows 11 DWM rounded corner &amp; border artifacts
/// - Precision click-through + native OLE DragOver/Drop via two-phase SetWindowRgn
/// - Focus save &amp; restore when entering/leaving Command state
/// </summary>
public sealed class OverlayWindowInterop
{
    private const uint DwmColorNone = 0xFFFFFFFE;
    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const nint WsPopup = unchecked((int)0x80000000);
    private const nint WsCaption = 0x00C00000;
    private const nint WsThickFrame = 0x00040000;
    private const nint WsBorder = 0x00800000;
    private const nint WsDlgFrame = 0x00400000;
    private const nint WsExLayered = 0x00080000;
    private const nint WsExToolWindow = 0x00000080;
    private const nint WsExTopmost = 0x00000008;
    private const nint WsExNoActivate = 0x08000000;
    private const nint WsExAppWindow = 0x00040000;

    public const uint WmKeyDown = 0x0100;

    public const uint WmActivate = 0x0006;
    public const uint WmHotKey = 0x0312;
    public const uint WmMouseActivate = 0x0021;
    public const uint WmClipboardUpdate = 0x031D;
    public const uint WmDisplayChange = 0x007E;
    public const uint WmDpiChanged = 0x02E0;
    public const nint MaNoActivate = 3;
    public const nint MaActivate = 1;

    private readonly HWND _hwnd;
    private HWND _previousForegroundHwnd;
    private bool _allowActivation;

    public nint Handle => HandleUtil.ToNint(_hwnd);

    public OverlayWindowInterop(nint hwnd)
    {
        _hwnd = HandleUtil.ToHwnd(hwnd);
    }

    public unsafe void ConfigureAsOverlay()
    {
        // Strip standard window frame/caption/border styles so Window rect == Client rect (0px non-client offset!)
        var style = GetWindowLongPtrCompat(_hwnd, GwlStyle);
        style = (style & ~(WsCaption | WsThickFrame | WsBorder | WsDlgFrame)) | WsPopup;
        SetWindowLongPtrCompat(_hwnd, GwlStyle, style);

        // Hide from Alt+Tab and taskbar, always on top, non-activating by default (SHL-3, SHL-4)
        var exStyle = GetWindowLongPtrCompat(_hwnd, GwlExStyle);
        exStyle = (exStyle | WsExToolWindow | WsExTopmost | WsExNoActivate) & ~WsExAppWindow;
        SetWindowLongPtrCompat(_hwnd, GwlExStyle, exStyle);

        // Strip Windows 11 DWM rounded border and drop shadow around oversized transparent canvas
        uint cornerPref = (uint)DWM_WINDOW_CORNER_PREFERENCE.DWMWCP_DONOTROUND;
        PInvoke.DwmSetWindowAttribute(_hwnd, DWMWINDOWATTRIBUTE.DWMWA_WINDOW_CORNER_PREFERENCE, &cornerPref, sizeof(uint));

        uint borderColor = DwmColorNone;
        PInvoke.DwmSetWindowAttribute(_hwnd, DWMWINDOWATTRIBUTE.DWMWA_BORDER_COLOR, &borderColor, sizeof(uint));

        var margins = new MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
        PInvoke.DwmExtendFrameIntoClientArea(_hwnd, in margins);

        // Ensure topmost z-order without activating
        PInvoke.SetWindowPos(
            _hwnd,
            new HWND(-1), // HWND_TOPMOST
            0, 0, 0, 0,
            SET_WINDOW_POS_FLAGS.SWP_NOMOVE |
            SET_WINDOW_POS_FLAGS.SWP_NOSIZE |
            SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE |
            SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED);
    }

    /// <summary>
    /// Configures a full-screen area selection window (Watch This / Screenshot) with zero border and
    /// hardware-composited OS translucency so the desktop underneath remains clearly visible.
    /// </summary>
    public static unsafe void ConfigureAsDimmedOverlay(nint hwndVal, byte alpha = 115)
    {
        var hwnd = HandleUtil.ToHwnd(hwndVal);
        var style = GetWindowLongPtrCompat(hwnd, GwlStyle);
        style = (style & ~(WsCaption | WsThickFrame | WsBorder | WsDlgFrame)) | WsPopup;
        SetWindowLongPtrCompat(hwnd, GwlStyle, style);

        var exStyle = GetWindowLongPtrCompat(hwnd, GwlExStyle);
        exStyle = (exStyle | WsExLayered | WsExToolWindow | WsExTopmost) & ~WsExAppWindow;
        SetWindowLongPtrCompat(hwnd, GwlExStyle, exStyle);

        uint cornerPref = (uint)DWM_WINDOW_CORNER_PREFERENCE.DWMWCP_DONOTROUND;
        PInvoke.DwmSetWindowAttribute(hwnd, DWMWINDOWATTRIBUTE.DWMWA_WINDOW_CORNER_PREFERENCE, &cornerPref, sizeof(uint));
        uint borderColor = DwmColorNone;
        PInvoke.DwmSetWindowAttribute(hwnd, DWMWINDOWATTRIBUTE.DWMWA_BORDER_COLOR, &borderColor, sizeof(uint));

        PInvoke.SetLayeredWindowAttributes(hwnd, new COLORREF(0), alpha, LAYERED_WINDOW_ATTRIBUTES_FLAGS.LWA_ALPHA);
        PInvoke.SetWindowPos(
            hwnd,
            new HWND(-1),
            0, 0, 0, 0,
            SET_WINDOW_POS_FLAGS.SWP_NOMOVE |
            SET_WINDOW_POS_FLAGS.SWP_NOSIZE |
            SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED);
        PInvoke.SetForegroundWindow(hwnd);
    }

    /// <summary>
    /// Plays the native Windows notification chime for Watch This / Timer completion (WAT-8).
    /// </summary>
    public static void PlayNotificationChime()
    {
        try { PInvoke.MessageBeep(MESSAGEBOX_STYLE.MB_ICONASTERISK); } catch { }
    }

    /// <summary>
    /// Sets OS-level window opacity (0.4..1.0) for pinned sticky notes (NOTE-5).
    /// </summary>
    public static void SetWindowOpacity(nint hwndVal, double opacity)
    {
        var hwnd = HandleUtil.ToHwnd(hwndVal);
        double clamped = Math.Clamp(opacity, 0.4, 1.0);
        byte alpha = (byte)Math.Round(clamped * 255.0);
        var exStyle = GetWindowLongPtrCompat(hwnd, GwlExStyle);
        if (alpha < 255)
        {
            if ((exStyle & WsExLayered) == 0)
            {
                SetWindowLongPtrCompat(hwnd, GwlExStyle, exStyle | WsExLayered);
            }
            PInvoke.SetLayeredWindowAttributes(hwnd, new COLORREF(0), alpha, LAYERED_WINDOW_ATTRIBUTES_FLAGS.LWA_ALPHA);
        }
        else if ((exStyle & WsExLayered) != 0)
        {
            PInvoke.SetLayeredWindowAttributes(hwnd, new COLORREF(0), 255, LAYERED_WINDOW_ATTRIBUTES_FLAGS.LWA_ALPHA);
        }
    }

    public void ShowNoActivate()
    {
        PInvoke.ShowWindow(_hwnd, SHOW_WINDOW_CMD.SW_SHOWNOACTIVATE);
    }

    public void HideOverlay()
    {
        PInvoke.ShowWindow(_hwnd, SHOW_WINDOW_CMD.SW_HIDE);
    }

    public void MoveAndSize(int xPx, int yPx, int widthPx, int heightPx)
    {
        PInvoke.SetWindowPos(
            _hwnd,
            new HWND(-1), // HWND_TOPMOST
            xPx, yPx, widthPx, heightPx,
            SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
    }

    /// <summary>
    /// Restricts both hit-testing and OLE drag-drop to the pill's rounded rectangle in physical pixels.
    /// Pixels outside pass clicks cleanly to browser tabs/apps underneath (SHL-2).
    /// Adds +2px AA pad (0% alpha via TransparentTintBackdrop) so anti-aliased edges never clip.
    /// </summary>
    public void UpdatePillHitRegion(double canvasWidthDip, double pillWidthDip, double pillHeightDip, double cornerRadiusDip, double dpiScale, int extraOvershootPx = 0)
    {
        if (pillWidthDip <= 0 || pillHeightDip <= 0)
        {
            // Empty 0x0 region when hidden
            var emptyRgn = PInvoke.CreateRectRgn(0, 0, 0, 0);
            if (PInvoke.SetWindowRgn(_hwnd, emptyRgn, false) == 0)
            {
                PInvoke.DeleteObject(emptyRgn);
            }
            return;
        }

        int pad = Math.Max(0, extraOvershootPx);

        double leftDip = (canvasWidthDip - pillWidthDip) * 0.5;
        int leftPx = Math.Max(0, (int)Math.Round(leftDip * dpiScale) - pad);
        int topPx = 0;
        int rightPx = (int)Math.Round((leftDip + pillWidthDip) * dpiScale) + pad + 1;
        int bottomPx = (int)Math.Round(pillHeightDip * dpiScale) + pad + 1;
        int ellipsePx = (int)Math.Round(cornerRadiusDip * dpiScale * 2.0);

        var hRgn = PInvoke.CreateRoundRectRgn(leftPx, topPx, rightPx, bottomPx, ellipsePx, ellipsePx);
        if (PInvoke.SetWindowRgn(_hwnd, hRgn, false) == 0)
        {
            // Delete ONLY on failure — Windows takes ownership of hRgn on success!
            PInvoke.DeleteObject(hRgn);
        }
    }

    /// <summary>
    /// Saves the currently focused external window and activates the island (Command state, SHL-4/SHL-5).
    /// </summary>
    public void ActivateAndCapturePreviousFocus()
    {
        var fg = PInvoke.GetForegroundWindow();
        if (fg != HWND.Null && fg != _hwnd)
        {
            _previousForegroundHwnd = fg;
        }

        SetActivationAllowed(true);
        PInvoke.SetForegroundWindow(_hwnd);
        PInvoke.BringWindowToTop(_hwnd);
    }

    /// <summary>
    /// Allows activation after user clicks inside Panel (SHL-4).
    /// </summary>
    public void AllowPanelFocus()
    {
        var fg = PInvoke.GetForegroundWindow();
        if (fg != HWND.Null && fg != _hwnd)
        {
            _previousForegroundHwnd = fg;
        }
        SetActivationAllowed(true);
        PInvoke.SetForegroundWindow(_hwnd);
    }

    /// <summary>
    /// Disables activation and restores focus to the previous window on leaving Command (SHL-5).
    /// </summary>
    public void RestorePreviousFocus(bool restoreForeground = true)
    {
        SetActivationAllowed(false);

        if (restoreForeground &&
            _previousForegroundHwnd != HWND.Null &&
            _previousForegroundHwnd != _hwnd &&
            PInvoke.IsWindow(_previousForegroundHwnd))
        {
            PInvoke.SetForegroundWindow(_previousForegroundHwnd);
        }
    }

    public void SetActivationAllowed(bool allowed)
    {
        _allowActivation = allowed;
        var exStyle = GetWindowLongPtrCompat(_hwnd, GwlExStyle);
        exStyle = allowed ? (exStyle & ~WsExNoActivate) : (exStyle | WsExNoActivate);
        SetWindowLongPtrCompat(_hwnd, GwlExStyle, exStyle);
    }

    public bool IsActivationAllowed => _allowActivation;

    public nint PreviousForegroundHwnd => HandleUtil.ToNint(_previousForegroundHwnd);

    public nint HandleMouseActivate() => _allowActivation ? MaActivate : MaNoActivate;

    public static bool IsPointInsideWindow(nint hwnd, int screenX, int screenY)
    {
        if (!PInvoke.GetWindowRect(HandleUtil.ToHwnd(hwnd), out var rect))
        {
            return false;
        }
        return screenX >= rect.left && screenX <= rect.right && screenY >= rect.top && screenY <= rect.bottom;
    }

    public static nint GetForegroundWindowHandle() => HandleUtil.ToNint(PInvoke.GetForegroundWindow());

    /// <summary>
    /// Checks whether an HWND belongs to the current process (e.g., WinUI ComboBox/MenuFlyout/SettingsWindow)
    /// so WM_ACTIVATE(WA_INACTIVE) does not falsely dismiss Panel when opening an in-app popup.
    /// </summary>
    public static unsafe bool IsOwnProcessWindow(nint hwnd)
    {
        if (hwnd == 0) return false;
        uint pid = 0;
        _ = PInvoke.GetWindowThreadProcessId(HandleUtil.ToHwnd(hwnd), &pid);
        return pid == (uint)Environment.ProcessId;
    }

    private static nint GetWindowLongPtrCompat(HWND hwnd, int index)
    {
        return PInvoke.GetWindowLongPtr(hwnd, (WINDOW_LONG_PTR_INDEX)index);
    }

    private static void SetWindowLongPtrCompat(HWND hwnd, int index, nint value)
    {
        PInvoke.SetWindowLongPtr(hwnd, (WINDOW_LONG_PTR_INDEX)index, value);
    }
}
