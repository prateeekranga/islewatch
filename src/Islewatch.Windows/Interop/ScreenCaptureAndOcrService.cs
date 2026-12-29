using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Islewatch.Core.Watch;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.Storage.Xps;

namespace Islewatch.Windows.Interop;

public sealed record RegionAttachment(
    nint WindowHwnd,
    string AppName,
    int RelativeX,
    int RelativeY,
    int Width,
    int Height);

/// <summary>
/// Captures window regions even when occluded by other windows (WAT-1 via PW_RENDERFULLCONTENT + DWM bounds),
/// stays 100% in-memory (WAT-5), lazy-loads Windows.Media.Ocr on first use (PRD §12),
/// and produces PNG bytes for Screenshot-to-something-useful (PRD §6.8).
/// </summary>
public sealed class ScreenCaptureAndOcrService
{
    private const uint PwRenderFullContent = 0x00000002;
    private readonly Lazy<OcrEngine?> _ocrEngine = new(OcrEngine.TryCreateFromUserProfileLanguages, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// Resolves the window underneath a screen-space selection box so Watch This moves with that window (PRD §6.6).
    /// </summary>
    public static unsafe RegionAttachment? AttachToWindowAtScreenRect(
        int screenX, int screenY, int width, int height, nint excludeHwnd = 0)
    {
        var center = new System.Drawing.Point(screenX + (width / 2), screenY + (height / 2));
        var hwnd = PInvoke.WindowFromPoint(center);
        if (hwnd == HWND.Null) return null;

        var root = PInvoke.GetAncestor(hwnd, global::Windows.Win32.UI.WindowsAndMessaging.GET_ANCESTOR_FLAGS.GA_ROOT);
        if (root != HWND.Null) hwnd = root;
        if (HandleUtil.ToNint(hwnd) == excludeHwnd) return null;

        RECT winRect;
        if (PInvoke.DwmGetWindowAttribute(hwnd, DWMWINDOWATTRIBUTE.DWMWA_EXTENDED_FRAME_BOUNDS, &winRect, (uint)sizeof(RECT)).Failed)
        {
            if (!PInvoke.GetWindowRect(hwnd, out winRect)) return null;
        }

        int relX = Math.Max(0, screenX - winRect.left);
        int relY = Math.Max(0, screenY - winRect.top);
        int clampedW = Math.Clamp(width, 8, Math.Max(8, (winRect.right - winRect.left) - relX));
        int clampedH = Math.Clamp(height, 8, Math.Max(8, (winRect.bottom - winRect.top) - relY));

        uint pid = 0;
        PInvoke.GetWindowThreadProcessId(hwnd, &pid);
        string appName = "Window";
        try
        {
            using var p = Process.GetProcessById((int)pid);
            appName = p.ProcessName;
        }
        catch { /* ignore */ }

        return new RegionAttachment(HandleUtil.ToNint(hwnd), appName, relX, relY, clampedW, clampedH);
    }

    public static bool IsWindowAvailable(nint hwnd)
    {
        var h = new HWND(hwnd);
        return h != HWND.Null && PInvoke.IsWindow(h) && PInvoke.IsWindowVisible(h) && !PInvoke.IsIconic(h);
    }

    /// <summary>
    /// Captures the attached region of a window (even if occluded!) as BGRA32 pixels in memory.
    /// Returns null if window is minimized or closed (WAT-2).
    /// </summary>
    public static unsafe (byte[] BgraPixels, int Width, int Height)? CaptureAttachedRegionBgra(RegionAttachment region)
    {
        var hwnd = new HWND(region.WindowHwnd);
        if (!IsWindowAvailable(region.WindowHwnd))
        {
            return null;
        }

        if (!PInvoke.GetWindowRect(hwnd, out var rawRect))
        {
            return null;
        }

        int winW = rawRect.right - rawRect.left;
        int winH = rawRect.bottom - rawRect.top;
        if (winW <= 0 || winH <= 0) return null;

        // Compute DWM shadow offset relative to GetWindowRect
        int offsetX = 0, offsetY = 0;
        RECT extRect;
        if (PInvoke.DwmGetWindowAttribute(hwnd, DWMWINDOWATTRIBUTE.DWMWA_EXTENDED_FRAME_BOUNDS, &extRect, (uint)sizeof(RECT)).Succeeded)
        {
            offsetX = extRect.left - rawRect.left;
            offsetY = extRect.top - rawRect.top;
        }

        var screenDc = PInvoke.GetDC(HWND.Null);
        if (screenDc == HDC.Null) return null;
        try
        {
            var memDc = PInvoke.CreateCompatibleDC(screenDc);
            if (memDc == HDC.Null) return null;
            try
            {
                var hBmp = PInvoke.CreateCompatibleBitmap(screenDc, winW, winH);
                if (hBmp == HBITMAP.Null) return null;
                try
                {
                    var old = PInvoke.SelectObject(memDc, hBmp);
                    try
                    {
                        bool captured = PInvoke.PrintWindow(hwnd, memDc, (PRINT_WINDOW_FLAGS)PwRenderFullContent);
                        if (!captured)
                        {
                            // Fallback to screen BitBlt at window coords
                            PInvoke.BitBlt(memDc, 0, 0, winW, winH, screenDc, rawRect.left, rawRect.top, ROP_CODE.SRCCOPY);
                        }
                    }
                    finally
                    {
                        PInvoke.SelectObject(memDc, old);
                    }

                    // Crop ROI into smaller bitmap for tiny CPU/RAM footprint
                    int cropX = Math.Clamp(offsetX + region.RelativeX, 0, Math.Max(0, winW - 1));
                    int cropY = Math.Clamp(offsetY + region.RelativeY, 0, Math.Max(0, winH - 1));
                    int cropW = Math.Clamp(region.Width, 1, winW - cropX);
                    int cropH = Math.Clamp(region.Height, 1, winH - cropY);

                    var roiDc = PInvoke.CreateCompatibleDC(screenDc);
                    if (roiDc == HDC.Null) return null;
                    try
                    {
                        var roiBmp = PInvoke.CreateCompatibleBitmap(screenDc, cropW, cropH);
                        if (roiBmp == HBITMAP.Null) return null;
                        try
                        {
                            var oldSrc = PInvoke.SelectObject(memDc, hBmp);
                            var oldRoi = PInvoke.SelectObject(roiDc, roiBmp);
                            try
                            {
                                PInvoke.BitBlt(roiDc, 0, 0, cropW, cropH, memDc, cropX, cropY, ROP_CODE.SRCCOPY);
                            }
                            finally
                            {
                                PInvoke.SelectObject(memDc, oldSrc);
                                PInvoke.SelectObject(roiDc, oldRoi);
                            }

                            var bgra = ReadBitmapBgra32(roiDc, roiBmp, cropW, cropH);
                            return bgra is not null ? (bgra, cropW, cropH) : null;
                        }
                        finally
                        {
                            PInvoke.DeleteObject(roiBmp);
                        }
                    }
                    finally
                    {
                        PInvoke.DeleteDC(roiDc);
                    }
                }
                finally
                {
                    PInvoke.DeleteObject(hBmp);
                }
            }
            finally
            {
                PInvoke.DeleteDC(memDc);
            }
        }
        finally
        {
            PInvoke.ReleaseDC(HWND.Null, screenDc);
        }
    }

    /// <summary>
    /// Captures an arbitrary screen rectangle as PNG bytes for Screenshot-to-something-useful (PRD §6.8).
    /// </summary>
    public static async Task<byte[]?> CaptureScreenRectAsPngAsync(int screenX, int screenY, int width, int height)
    {
        if (width < 4 || height < 4) return null;
        // Offload synchronous GDI BitBlt/GetDIBits off the UI thread (Medium #13)
        var bgra = await Task.Run(() => CaptureScreenRectBgra(screenX, screenY, width, height)).ConfigureAwait(false);
        if (bgra is null) return null;

        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Ignore,
            (uint)width,
            (uint)height,
            96,
            96,
            bgra);
        await encoder.FlushAsync();
        stream.Seek(0);

        var result = new byte[stream.Size];
        await stream.ReadAsync(result.AsBuffer(), (uint)result.Length, InputStreamOptions.None);
        return result;
    }

    public static GrayscaleFrame DownsampleToGrayscale(byte[] bgra, int srcWidth, int srcHeight, int maxDim = 96)
    {
        int dstW = Math.Min(srcWidth, maxDim);
        int dstH = Math.Min(srcHeight, Math.Max(4, (int)Math.Round(srcHeight * ((double)dstW / Math.Max(1, srcWidth)))));
        var pixels = new byte[dstW * dstH];

        for (int y = 0; y < dstH; y++)
        {
            int sy = Math.Min(srcHeight - 1, (y * srcHeight) / dstH);
            for (int x = 0; x < dstW; x++)
            {
                int sx = Math.Min(srcWidth - 1, (x * srcWidth) / dstW);
                int idx = ((sy * srcWidth) + sx) * 4;
                // BT.601 luma from BGRA
                pixels[(y * dstW) + x] = (byte)((bgra[idx] * 29 + bgra[idx + 1] * 150 + bgra[idx + 2] * 77) >> 8);
            }
        }

        return new GrayscaleFrame(dstW, dstH, pixels, DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Lazy-loads Windows.Media.Ocr on first use (PRD §12) and extracts text from an in-memory BGRA frame.
    /// </summary>
    public async Task<string?> RecognizeTextAsync(byte[] bgra, int width, int height)
    {
        var engine = _ocrEngine.Value;
        if (engine is null || width <= 0 || height <= 0)
        {
            return null;
        }

        using var softwareBitmap = SoftwareBitmap.CreateCopyFromBuffer(
            bgra.AsBuffer(),
            BitmapPixelFormat.Bgra8,
            width,
            height,
            BitmapAlphaMode.Ignore);

        var ocrResult = await engine.RecognizeAsync(softwareBitmap);
        return ocrResult?.Text;
    }

    private static unsafe byte[]? CaptureScreenRectBgra(int screenX, int screenY, int width, int height)
    {
        var screenDc = PInvoke.GetDC(HWND.Null);
        if (screenDc == HDC.Null) return null;
        try
        {
            var memDc = PInvoke.CreateCompatibleDC(screenDc);
            if (memDc == HDC.Null) return null;
            try
            {
                var hBmp = PInvoke.CreateCompatibleBitmap(screenDc, width, height);
                if (hBmp == HBITMAP.Null) return null;
                try
                {
                    var old = PInvoke.SelectObject(memDc, hBmp);
                    try
                    {
                        PInvoke.BitBlt(memDc, 0, 0, width, height, screenDc, screenX, screenY, ROP_CODE.SRCCOPY);
                    }
                    finally
                    {
                        PInvoke.SelectObject(memDc, old);
                    }
                    return ReadBitmapBgra32(memDc, hBmp, width, height);
                }
                finally
                {
                    PInvoke.DeleteObject(hBmp);
                }
            }
            finally
            {
                PInvoke.DeleteDC(memDc);
            }
        }
        finally
        {
            PInvoke.ReleaseDC(HWND.Null, screenDc);
        }
    }

    private static unsafe byte[]? ReadBitmapBgra32(HDC hdc, HBITMAP hBmp, int width, int height)
    {
        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0 // BI_RGB
            }
        };

        var pixels = new byte[width * height * 4];
        fixed (byte* ptr = pixels)
        {
            int lines = PInvoke.GetDIBits(hdc, hBmp, 0, (uint)height, ptr, &bmi, DIB_USAGE.DIB_RGB_COLORS);
            if (lines <= 0) return null;
        }

        // GDI BitBlt / PrintWindow leaves alpha bytes as 0x00 on opaque desktop windows; normalize to opaque 0xFF
        for (int i = 3; i < pixels.Length; i += 4)
        {
            pixels[i] = 255;
        }

        return pixels;
    }
}
