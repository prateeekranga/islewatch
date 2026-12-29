using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.UI.Shell;

namespace Islewatch.Windows.Interop;

/// <summary>
/// Detects exclusive full-screen games, borderless full-screen video/games, and Windows presentation mode (SHL-6).
/// </summary>
public static class FullScreenDetector
{
    private static readonly HashSet<string> DesktopShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow"
    };

    public static unsafe bool ShouldHideForFullScreen(nint ownHwnd, MonitorBounds targetMonitor)
    {
        // 1. Official Windows notification/presentation state check
        if (PInvoke.SHQueryUserNotificationState(out var state).Succeeded)
        {
            if (state is QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN
                      or QUERY_USER_NOTIFICATION_STATE.QUNS_PRESENTATION_MODE)
            {
                return true;
            }
        }

        // 2. Borderless full-screen check on the target monitor (PRD §9.1)
        var fg = PInvoke.GetForegroundWindow();
        if (fg == HWND.Null || HandleUtil.ToNint(fg) == ownHwnd || !PInvoke.IsWindowVisible(fg) || PInvoke.IsIconic(fg))
        {
            return false;
        }

        var className = GetWindowClassName(fg);
        if (DesktopShellClasses.Contains(className))
        {
            return false;
        }

        // Standard maximized desktop windows (with both title-bar caption & resizable frame)
        // are NOT borderless full-screen, even if the Windows taskbar is set to auto-hide.
        const long wsCaption = 0x00C00000;
        const long wsThickFrame = 0x00040000;
        long style = PInvoke.GetWindowLongPtr(fg, global::Windows.Win32.UI.WindowsAndMessaging.WINDOW_LONG_PTR_INDEX.GWL_STYLE).ToInt64();
        if (PInvoke.IsZoomed(fg) && (style & wsCaption) == wsCaption && (style & wsThickFrame) == wsThickFrame)
        {
            return false;
        }

        RECT bounds;
        var hr = PInvoke.DwmGetWindowAttribute(fg, DWMWINDOWATTRIBUTE.DWMWA_EXTENDED_FRAME_BOUNDS, &bounds, (uint)sizeof(RECT));
        if (hr.Failed && !PInvoke.GetWindowRect(fg, out bounds))
        {
            return false;
        }

        const int tolerancePx = 2;
        bool coversTargetMonitor =
            bounds.left <= targetMonitor.LeftPx + tolerancePx &&
            bounds.top <= targetMonitor.TopPx + tolerancePx &&
            bounds.right >= targetMonitor.LeftPx + targetMonitor.WidthPx - tolerancePx &&
            bounds.bottom >= targetMonitor.TopPx + targetMonitor.HeightPx - tolerancePx;

        return coversTargetMonitor;
    }

    private static unsafe string GetWindowClassName(HWND hwnd)
    {
        char* buffer = stackalloc char[128];
        int len = PInvoke.GetClassName(hwnd, buffer, 128);
        return len > 0 ? new string(buffer, 0, len) : string.Empty;
    }
}
