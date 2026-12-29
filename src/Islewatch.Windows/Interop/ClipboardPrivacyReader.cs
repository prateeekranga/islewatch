using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Islewatch.Core.Ai;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Memory;
using Windows.Win32.System.Threading;

namespace Islewatch.Windows.Interop;

public sealed record ClipboardSnapshot(
    string? Text,
    string? SourceUrl,
    string? SourceProcessName,
    bool BlockedAsPrivate);

/// <summary>
/// Privacy-first Win32 clipboard reader implementing PRD §9.4, CPY-2, CPY-3, RES-1, RES-2.
/// Checks ALL private clipboard markers and password-manager process deny-list BEFORE ever reading CF_UNICODETEXT.
/// Also ignores Islewatch's own clipboard writes to prevent SmartCopy/CollectMode feedback loops.
/// </summary>
public sealed partial class ClipboardPrivacyReader : IDisposable
{
    private const uint CfUnicodeText = 13;

    public static readonly HashSet<string> DefaultIgnoredProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "1Password", "1Password.exe", "Bitwarden", "Bitwarden.exe",
        "KeePass", "KeePass.exe", "KeePassXC", "KeePassXC.exe",
        "Dashlane", "LastPass", "RoboForm", "Enpass", "NordPass", "ProtonPass"
    };

    private readonly HWND _listenerHwnd;
    private readonly uint _fmtExcludeMonitor;
    private readonly uint _fmtViewerIgnore;
    private readonly uint _fmtCanIncludeHistory;
    private readonly uint _fmtHtmlFormat;
    private readonly ConcurrentDictionary<string, byte> _ignoredProcesses = new(StringComparer.OrdinalIgnoreCase);

    private int _lastSequenceNumber;
    private bool _listening;
    private int _suppressionDepth;

    public ClipboardPrivacyReader(nint listenerHwnd, IEnumerable<string>? additionalIgnoredProcesses = null)
    {
        _listenerHwnd = HandleUtil.ToHwnd(listenerHwnd);
        _fmtExcludeMonitor = PInvoke.RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
        _fmtViewerIgnore = PInvoke.RegisterClipboardFormat("Clipboard Viewer Ignore");
        _fmtCanIncludeHistory = PInvoke.RegisterClipboardFormat("CanIncludeInClipboardHistory");
        _fmtHtmlFormat = PInvoke.RegisterClipboardFormat("HTML Format");

        foreach (var p in DefaultIgnoredProcesses) _ignoredProcesses[p] = 1;
        if (additionalIgnoredProcesses is not null)
        {
            foreach (var p in additionalIgnoredProcesses)
            {
                if (!string.IsNullOrWhiteSpace(p)) _ignoredProcesses[p] = 1;
            }
        }
    }

    public IDisposable SuppressNotificationsScope()
    {
        Interlocked.Increment(ref _suppressionDepth);
        return new ScopeExit(() => Interlocked.Decrement(ref _suppressionDepth));
    }

    public bool IsSuppressed => Volatile.Read(ref _suppressionDepth) > 0;

    public void StartListening()
    {
        if (_listening || _listenerHwnd == HWND.Null) return;
        Volatile.Write(ref _lastSequenceNumber, unchecked((int)PInvoke.GetClipboardSequenceNumber()));
        _listening = PInvoke.AddClipboardFormatListener(_listenerHwnd);
    }

    public void SetIgnoredProcess(string processName, bool ignored)
    {
        if (ignored) _ignoredProcesses[processName] = 1;
        else _ignoredProcesses.TryRemove(processName, out _);
    }

    /// <summary>
    /// Reads current clipboard text and optional HTML SourceURL, strictly respecting privacy flags (PRD §9.4).
    /// </summary>
    public async Task<ClipboardSnapshot?> TryReadSnapshotAsync(bool requireNewSequence = true, CancellationToken ct = default)
    {
        var seq = unchecked((int)PInvoke.GetClipboardSequenceNumber());
        if (requireNewSequence && seq == Volatile.Read(ref _lastSequenceNumber))
        {
            return null;
        }

        // Check source process BEFORE opening clipboard
        var (ownerProc, ownerPid, ownerTitle) = GetClipboardOwnerInfo();

        // Ignore our own clipboard writes during listener-driven SmartCopy/CollectMode (prevents feedback loop!)
        if (requireNewSequence && ownerPid == (uint)Environment.ProcessId)
        {
            Interlocked.Exchange(ref _lastSequenceNumber, seq);
            return null;
        }

        if (!string.IsNullOrWhiteSpace(ownerProc) &&
            (_ignoredProcesses.ContainsKey(ownerProc) || _ignoredProcesses.ContainsKey(Path.GetFileNameWithoutExtension(ownerProc))))
        {
            if (requireNewSequence) Interlocked.Exchange(ref _lastSequenceNumber, seq);
            return new ClipboardSnapshot(null, null, ownerProc, BlockedAsPrivate: true);
        }

        bool opened = false;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (PInvoke.OpenClipboard(_listenerHwnd))
            {
                opened = true;
                break;
            }
            await Task.Delay(20, ct).ConfigureAwait(false);
        }

        if (!opened)
        {
            // Do NOT advance _lastSequenceNumber when OpenClipboard fails so a subsequent retry can read it.
            return null;
        }

        if (requireNewSequence)
        {
            Interlocked.Exchange(ref _lastSequenceNumber, seq);
        }

        try
        {
            // Privacy check 1 & 2: presence of exclusion formats (PRD §9.4)
            if ((_fmtExcludeMonitor != 0 && PInvoke.IsClipboardFormatAvailable(_fmtExcludeMonitor)) ||
                (_fmtViewerIgnore != 0 && PInvoke.IsClipboardFormatAvailable(_fmtViewerIgnore)))
            {
                return new ClipboardSnapshot(null, null, ownerProc, BlockedAsPrivate: true);
            }

            // Privacy check 3: CanIncludeInClipboardHistory == 0 or unreadable (fail closed, Medium #15)
            if (_fmtCanIncludeHistory != 0 && PInvoke.IsClipboardFormatAvailable(_fmtCanIncludeHistory))
            {
                if (ReadDwordFormat(_fmtCanIncludeHistory) is null or 0)
                {
                    return new ClipboardSnapshot(null, null, ownerProc, BlockedAsPrivate: true);
                }
            }

            string? text = PInvoke.IsClipboardFormatAvailable(CfUnicodeText) ? ReadUnicodeText() : null;
            bool isPrivateBrowser = IsPrivateWindowTitle(ownerTitle);
            string? sourceUrl = (!isPrivateBrowser && _fmtHtmlFormat != 0 && PInvoke.IsClipboardFormatAvailable(_fmtHtmlFormat))
                ? ReadHtmlSourceUrl()
                : null;

            return new ClipboardSnapshot(text, sourceUrl, ownerProc, BlockedAsPrivate: false);
        }
        finally
        {
            PInvoke.CloseClipboard();
        }
    }

    public static bool TrySetUnicodeText(nint ownerHwnd, string text)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (TrySetUnicodeTextOnce(ownerHwnd, text))
            {
                return true;
            }
            if (attempt < 4) Thread.Sleep(15);
        }
        return false;
    }

    public static async Task<bool> TrySetUnicodeTextAsync(nint ownerHwnd, string text, CancellationToken ct = default)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (TrySetUnicodeTextOnce(ownerHwnd, text))
            {
                return true;
            }
            if (attempt < 4) await Task.Delay(20, ct).ConfigureAwait(false);
        }
        return false;
    }

    private static bool TrySetUnicodeTextOnce(nint ownerHwnd, string text)
    {
        if (!PInvoke.OpenClipboard(HandleUtil.ToHwnd(ownerHwnd)))
        {
            return false;
        }

        try
        {
            PInvoke.EmptyClipboard();
            var byteCount = (nuint)((text.Length + 1) * sizeof(char));
            var hGlobal = PInvoke.GlobalAlloc(GLOBAL_ALLOC_FLAGS.GMEM_MOVEABLE, byteCount);
            if (hGlobal == HGLOBAL.Null) return false;

            unsafe
            {
                var ptr = PInvoke.GlobalLock(hGlobal);
                if (ptr is null)
                {
                    PInvoke.GlobalFree(hGlobal);
                    return false;
                }
                try
                {
                    fixed (char* src = text)
                    {
                        Buffer.MemoryCopy(src, ptr, byteCount, (nuint)(text.Length * sizeof(char)));
                    }
                    ((char*)ptr)[text.Length] = '\0';
                }
                finally
                {
                    PInvoke.GlobalUnlock(hGlobal);
                }
            }

            var setResult = PInvoke.SetClipboardData(CfUnicodeText, HandleUtil.FromHGlobal(hGlobal));
            if (setResult == HANDLE.Null)
            {
                PInvoke.GlobalFree(hGlobal);
                return false;
            }
            return true;
        }
        finally
        {
            PInvoke.CloseClipboard();
        }
    }

    private static unsafe int? ReadDwordFormat(uint format)
    {
        var handle = PInvoke.GetClipboardData(format);
        if (handle == HANDLE.Null) return null;

        var hGlobal = new HGLOBAL(handle.Value);
        var ptr = PInvoke.GlobalLock(hGlobal);
        if (ptr is null) return null;
        try
        {
            var size = PInvoke.GlobalSize(hGlobal);
            return size >= 4 ? *(int*)ptr : null;
        }
        finally
        {
            PInvoke.GlobalUnlock(hGlobal);
        }
    }

    private static unsafe string? ReadUnicodeText()
    {
        var handle = PInvoke.GetClipboardData(CfUnicodeText);
        if (handle == HANDLE.Null) return null;

        var hGlobal = new HGLOBAL(handle.Value);
        var ptr = PInvoke.GlobalLock(hGlobal);
        if (ptr is null) return null;
        try
        {
            // Bound string read to GlobalSize / 2 so missing NUL terminator can never over-read
            int maxChars = (int)Math.Min(int.MaxValue / 2, (ulong)PInvoke.GlobalSize(hGlobal) / 2);
            if (maxChars <= 0) return null;
            var span = new ReadOnlySpan<char>(ptr, maxChars);
            int nul = span.IndexOf('\0');
            return new string(nul >= 0 ? span[..nul] : span);
        }
        finally
        {
            PInvoke.GlobalUnlock(hGlobal);
        }
    }

    private unsafe string? ReadHtmlSourceUrl()
    {
        var handle = PInvoke.GetClipboardData(_fmtHtmlFormat);
        if (handle == HANDLE.Null) return null;

        var hGlobal = new HGLOBAL(handle.Value);
        var ptr = PInvoke.GlobalLock(hGlobal);
        if (ptr is null) return null;
        try
        {
            // Read only first 2 KB of CF_HTML UTF-8 header (Advisor recommendation)
            int maxLen = (int)Math.Min(2048, (ulong)PInvoke.GlobalSize(hGlobal));
            if (maxLen <= 0) return null;
            var header = Encoding.UTF8.GetString((byte*)ptr, maxLen);
            var m = SourceUrlRegex().Match(header);
            if (m.Success && AiSafety.IsSafeExternalUrl(m.Groups[1].Value.Trim(), out var uri) && uri is not null)
            {
                return uri.AbsoluteUri;
            }
            return null;
        }
        finally
        {
            PInvoke.GlobalUnlock(hGlobal);
        }
    }

    private static unsafe (string? ProcessName, uint Pid, string WindowTitle) GetClipboardOwnerInfo()
    {
        var owner = PInvoke.GetClipboardOwner();
        if (owner == HWND.Null)
        {
            // Fallback to foreground window when owner HWND is null
            owner = PInvoke.GetForegroundWindow();
        }
        if (owner == HWND.Null) return (null, 0, string.Empty);

        uint pid = 0;
        _ = PInvoke.GetWindowThreadProcessId(owner, &pid);
        string title = string.Empty;
        int tlen = PInvoke.GetWindowTextLength(owner);
        if (tlen > 0 && tlen < 512)
        {
            char* tbuf = stackalloc char[tlen + 1];
            int read = PInvoke.GetWindowText(owner, tbuf, tlen + 1);
            if (read > 0) title = new string(tbuf, 0, read);
        }

        if (pid == 0) return (null, 0, title);

        var procHandle = PInvoke.OpenProcess(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (procHandle == HANDLE.Null) return (null, pid, title);

        try
        {
            uint len = 260;
            char* buf = stackalloc char[260];
            if (PInvoke.QueryFullProcessImageName(procHandle, PROCESS_NAME_FORMAT.PROCESS_NAME_WIN32, buf, &len))
            {
                var fullPath = new string(buf, 0, (int)len);
                return (Path.GetFileName(fullPath), pid, title);
            }
            return (null, pid, title);
        }
        finally
        {
            PInvoke.CloseHandle(procHandle);
        }
    }

    private static bool IsPrivateWindowTitle(string title) =>
        title.Contains("InPrivate", StringComparison.OrdinalIgnoreCase) ||
        title.Contains("Incognito", StringComparison.OrdinalIgnoreCase) ||
        title.Contains("Private Browsing", StringComparison.OrdinalIgnoreCase);

    private sealed class ScopeExit(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    public void Dispose()
    {
        if (_listening && _listenerHwnd != HWND.Null)
        {
            PInvoke.RemoveClipboardFormatListener(_listenerHwnd);
            _listening = false;
        }
    }

    [GeneratedRegex(@"^SourceURL:([^\r\n]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex SourceUrlRegex();
}
