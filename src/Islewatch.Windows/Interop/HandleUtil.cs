using Windows.Win32.Foundation;

namespace Islewatch.Windows.Interop;

internal static unsafe class HandleUtil
{
    public static nint ToNint(HWND h) => (nint)h.Value;
    public static HWND ToHwnd(nint p) => new((void*)p);
    public static HANDLE ToHandle(nint p) => new((void*)p);
    public static HGLOBAL ToHGlobal(HANDLE h) => new(h.Value);
    public static HANDLE FromHGlobal(HGLOBAL h) => new(h.Value);
}
