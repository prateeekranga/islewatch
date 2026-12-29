using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.HiDpi;

namespace Islewatch.Windows.Interop;

public enum MonitorSelectionMode
{
    Primary,
    FollowMouse,
    Fixed
}

public sealed record MonitorBounds(
    string DeviceName,
    int LeftPx,
    int TopPx,
    int WidthPx,
    int HeightPx,
    int WorkLeftPx,
    int WorkTopPx,
    int WorkWidthPx,
    int WorkHeightPx,
    double DpiScale,
    bool IsPrimary);

/// <summary>
/// Multi-monitor enumeration, DPI scaling, pill placement (SHL-1, SHL-7, SHL-8),
/// and pinned-note off-screen recovery (NOTE-4).
/// </summary>
public static class MonitorService
{
    public static unsafe IReadOnlyList<MonitorBounds> GetMonitors()
    {
        var results = new List<MonitorBounds>();
        PInvoke.EnumDisplayMonitors(
            HDC.Null,
            null,
            (hMonitor, _, _, _) =>
            {
                var info = new MONITORINFOEXW();
                info.monitorInfo.cbSize = (uint)Marshal.SizeOf<MONITORINFOEXW>();

                if (PInvoke.GetMonitorInfo(hMonitor, (MONITORINFO*)&info))
                {
                    double dpiScale = 1.0;
                    if (PInvoke.GetDpiForMonitor(hMonitor, MONITOR_DPI_TYPE.MDT_EFFECTIVE_DPI, out uint dpiX, out _).Succeeded && dpiX > 0)
                    {
                        dpiScale = dpiX / 96.0;
                    }

                    var rc = info.monitorInfo.rcMonitor;
                    var work = info.monitorInfo.rcWork;
                    bool isPrimary = (info.monitorInfo.dwFlags & 1) != 0;
                    var name = info.szDevice.ToString().TrimEnd('\0');

                    results.Add(new MonitorBounds(
                        DeviceName: name,
                        LeftPx: rc.left,
                        TopPx: rc.top,
                        WidthPx: rc.right - rc.left,
                        HeightPx: rc.bottom - rc.top,
                        WorkLeftPx: work.left,
                        WorkTopPx: work.top,
                        WorkWidthPx: work.right - work.left,
                        WorkHeightPx: work.bottom - work.top,
                        DpiScale: dpiScale,
                        IsPrimary: isPrimary));
                }

                return true;
            },
            0);
        return results;
    }

    public static MonitorBounds ResolveTargetMonitor(MonitorSelectionMode mode, string? fixedDeviceName = null)
    {
        var monitors = GetMonitors();
        if (monitors.Count == 0)
        {
            return new MonitorBounds("PRIMARY", 0, 0, 1920, 1080, 0, 0, 1920, 1040, 1.0, true);
        }

        if (mode == MonitorSelectionMode.Fixed && !string.IsNullOrWhiteSpace(fixedDeviceName))
        {
            var match = monitors.FirstOrDefault(m => string.Equals(m.DeviceName, fixedDeviceName, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }

        if (mode == MonitorSelectionMode.FollowMouse && PInvoke.GetCursorPos(out var pt))
        {
            var underMouse = monitors.FirstOrDefault(m =>
                pt.X >= m.LeftPx && pt.X < m.LeftPx + m.WidthPx &&
                pt.Y >= m.TopPx && pt.Y < m.TopPx + m.HeightPx);
            if (underMouse is not null) return underMouse;
        }

        return monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors[0];
    }

    /// <summary>
    /// Computes top-centered physical pixel coordinates for the oversized canvas window (SHL-1: 6 effective px from top).
    /// </summary>
    public static (int X, int Y, int WidthPx, int HeightPx) ComputeCanvasRectPx(
        MonitorBounds monitor, double canvasWidthDip, double canvasHeightDip, double topMarginDip = 6.0)
    {
        int wPx = (int)Math.Round(canvasWidthDip * monitor.DpiScale);
        int hPx = (int)Math.Round(canvasHeightDip * monitor.DpiScale);
        int xPx = monitor.LeftPx + ((monitor.WidthPx - wPx) / 2);
        int yPx = monitor.TopPx + (int)Math.Round(topMarginDip * monitor.DpiScale);
        return (xPx, yPx, wPx, hPx);
    }

    /// <summary>
    /// Ensures a pinned sticky note returns to a visible monitor if its saved monitor was disconnected (NOTE-4).
    /// </summary>
    public static (double X, double Y, string MonitorName) ClampNotePosition(
        string savedMonitor, double x, double y, double width, double height)
    {
        var monitors = GetMonitors();
        if (monitors.Count == 0)
        {
            return (Math.Max(20, x), Math.Max(60, y), savedMonitor);
        }

        var target = monitors.FirstOrDefault(m => string.Equals(m.DeviceName, savedMonitor, StringComparison.OrdinalIgnoreCase))
            ?? monitors.FirstOrDefault(m =>
                x >= m.WorkLeftPx && x < m.WorkLeftPx + m.WorkWidthPx &&
                y >= m.WorkTopPx && y < m.WorkTopPx + m.WorkHeightPx)
            ?? monitors.FirstOrDefault(m => m.IsPrimary)
            ?? monitors[0];

        double clampedX = Math.Clamp(x, target.WorkLeftPx + 8, Math.Max(target.WorkLeftPx + 8, target.WorkLeftPx + target.WorkWidthPx - width - 8));
        double clampedY = Math.Clamp(y, target.WorkTopPx + 48, Math.Max(target.WorkTopPx + 48, target.WorkTopPx + target.WorkHeightPx - height - 8));
        return (clampedX, clampedY, target.DeviceName);
    }
}
