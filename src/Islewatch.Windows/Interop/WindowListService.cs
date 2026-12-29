using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Islewatch.Windows.Interop;

public sealed record OpenWindowInfo(
    nint Handle,
    string Title,
    string ProcessName,
    int ProcessId,
    bool IsMinimized);

public sealed record ProcessResourceUsage(
    int ProcessId,
    string ProcessName,
    double CpuPercent,
    double MemoryMb);

/// <summary>
/// Enumerates visible Alt+Tab windows (skipping cloaked UWP/system windows via DWMWA_CLOAKED, RUN-1/RUN-5)
/// and computes top CPU/memory processes on demand ONLY while Tasks view is visible (RUN-4).
/// </summary>
public sealed class WindowListService
{
    private const int GwlExStyle = -20;
    private const nint WsExToolWindow = 0x00000080;
    private const uint WmClose = 0x0010;

    private readonly Dictionary<int, (TimeSpan TotalCpu, DateTimeOffset SampledAt)> _cpuSamples = [];

    public static unsafe IReadOnlyList<OpenWindowInfo> ListOpenWindows(nint excludeHwnd = 0)
    {
        var results = new List<OpenWindowInfo>();
        PInvoke.EnumWindows((hwnd, _) =>
        {
            if (HandleUtil.ToNint(hwnd) == excludeHwnd || !PInvoke.IsWindowVisible(hwnd))
            {
                return true;
            }

            if (PInvoke.GetWindow(hwnd, GET_WINDOW_CMD.GW_OWNER) != HWND.Null)
            {
                return true;
            }

            var exStyle = PInvoke.GetWindowLongPtr(hwnd, (WINDOW_LONG_PTR_INDEX)GwlExStyle);
            if ((exStyle & WsExToolWindow) != 0)
            {
                return true;
            }

            uint cloaked = 0;
            if (PInvoke.DwmGetWindowAttribute(hwnd, DWMWINDOWATTRIBUTE.DWMWA_CLOAKED, &cloaked, sizeof(uint)).Succeeded && cloaked != 0)
            {
                return true;
            }

            int len = PInvoke.GetWindowTextLength(hwnd);
            if (len <= 0)
            {
                return true;
            }

            var titleBuf = new char[len + 1];
            string title;
            fixed (char* ptr = titleBuf)
            {
                int actual = PInvoke.GetWindowText(hwnd, ptr, titleBuf.Length);
                title = actual > 0 ? new string(ptr, 0, actual) : string.Empty;
            }

            if (string.IsNullOrWhiteSpace(title))
            {
                return true;
            }

            uint pid = 0;
            PInvoke.GetWindowThreadProcessId(hwnd, &pid);
            string procName = GetProcessNameSafe((int)pid);

            results.Add(new OpenWindowInfo(HandleUtil.ToNint(hwnd), title, procName, (int)pid, PInvoke.IsIconic(hwnd)));
            return true;
        }, 0);
        return results;
    }

    public static void ActivateWindow(nint hwnd)
    {
        var h = new HWND(hwnd);
        if (!PInvoke.IsWindow(h)) return;
        if (PInvoke.IsIconic(h))
        {
            PInvoke.ShowWindow(h, SHOW_WINDOW_CMD.SW_RESTORE);
        }
        PInvoke.SetForegroundWindow(h);
    }

    public static void RequestCloseWindow(nint hwnd)
    {
        var h = new HWND(hwnd);
        if (PInvoke.IsWindow(h))
        {
            PInvoke.PostMessage(h, WmClose, 0, 0);
        }
    }

    public static bool TryEndProcess(int processId)
    {
        try
        {
            using var proc = Process.GetProcessById(processId);
            proc.Kill(entireProcessTree: false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public (IReadOnlyList<ProcessResourceUsage> TopCpu, IReadOnlyList<ProcessResourceUsage> TopMemory) SampleTopProcesses(int topCount = 3)
    {
        var now = DateTimeOffset.UtcNow;
        var cpuCount = Math.Max(1, Environment.ProcessorCount);
        var usages = new List<ProcessResourceUsage>();
        var alivePids = new HashSet<int>();

        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id <= 4) continue;
                alivePids.Add(p.Id);
                double memMb = p.WorkingSet64 / (1024.0 * 1024.0);
                double cpuPct = 0;

                try
                {
                    var totalCpu = p.TotalProcessorTime;
                    if (_cpuSamples.TryGetValue(p.Id, out var prev))
                    {
                        var elapsedMs = (now - prev.SampledAt).TotalMilliseconds;
                        if (elapsedMs > 100)
                        {
                            var cpuDeltaMs = (totalCpu - prev.TotalCpu).TotalMilliseconds;
                            cpuPct = Math.Clamp((cpuDeltaMs / (elapsedMs * cpuCount)) * 100.0, 0, 100);
                        }
                    }
                    _cpuSamples[p.Id] = (totalCpu, now);
                }
                catch
                {
                    // Access denied for protected system processes
                }

                usages.Add(new ProcessResourceUsage(p.Id, p.ProcessName, Math.Round(cpuPct, 1), Math.Round(memMb, 1)));
            }
            catch
            {
                // Process exited during iteration
            }
            finally
            {
                p.Dispose();
            }
        }

        // Prune exited PIDs so dictionary never grows unbounded
        foreach (var stale in _cpuSamples.Keys.Where(id => !alivePids.Contains(id)).ToList())
        {
            _cpuSamples.Remove(stale);
        }

        // Aggregate by process name (e.g. multiple Edge/Chrome tabs grouped cleanly)
        var grouped = usages
            .GroupBy(u => u.ProcessName, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ProcessResourceUsage(
                g.First().ProcessId,
                g.Key,
                Math.Round(g.Sum(x => x.CpuPercent), 1),
                Math.Round(g.Sum(x => x.MemoryMb), 1)))
            .ToList();

        var topCpu = grouped.OrderByDescending(u => u.CpuPercent).Take(topCount).ToList();
        var topMem = grouped.OrderByDescending(u => u.MemoryMb).Take(topCount).ToList();
        return (topCpu, topMem);
    }

    private static string GetProcessNameSafe(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.ProcessName;
        }
        catch
        {
            return "App";
        }
    }
}
