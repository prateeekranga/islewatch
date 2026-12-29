using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Input.KeyboardAndMouse;

namespace Islewatch.Windows.Interop;

public sealed record CapturedSelection(
    string Text,
    nint SourceHwnd,
    string SourceWindowTitle,
    string SourceProcessName,
    string? SourceUrl,
    bool IsPrivateBrowser);

public enum ReplaceResultKind
{
    Replaced,
    CopiedBecauseFocusMoved,
    CopiedBecauseTargetClosed,
    Failed
}

/// <summary>
/// Captures selected text from any non-elevated app and safely replaces it via Ctrl+V ONLY if the original
/// target window is still focused (PRD §6.7 AI-8, §6.11 RES-1/RES-2, §9.1).
/// Restores the user's previous clipboard content after both capture and paste.
/// </summary>
public static class SelectionAndPasteInterop
{
    private const ushort VkControl = 0x11;
    private const ushort VkC = 0x43;
    private const ushort VkV = 0x56;

    public static async Task<CapturedSelection?> CaptureSelectionAsync(
        nint ownHwnd,
        ClipboardPrivacyReader clipboardReader,
        CancellationToken ct = default)
    {
        var fg = PInvoke.GetForegroundWindow();
        if (fg == HWND.Null || HandleUtil.ToNint(fg) == ownHwnd)
        {
            return null;
        }

        string windowTitle = GetWindowTitle(fg);
        string procName = GetProcessName(fg);
        bool isPrivateBrowser = IsPrivateBrowsingTitle(windowTitle);

        using var suppress = clipboardReader.SuppressNotificationsScope();

        // Wait briefly for Alt/Shift release from global hotkey so Ctrl+C isn't delivered as Ctrl+Alt+Shift+C (High #8)
        await WaitForModifiersReleasedAsync(ct).ConfigureAwait(false);

        // Snapshot existing clipboard text so we can restore it (PRD §9.1)
        var prior = await clipboardReader.TryReadSnapshotAsync(requireNewSequence: false, ct).ConfigureAwait(false);
        string? priorText = prior is { BlockedAsPrivate: false } ? prior.Text : null;
        uint seqBefore = PInvoke.GetClipboardSequenceNumber();

        SendCtrlChord(VkC);

        // Wait up to 220ms for target app to update the clipboard
        for (int i = 0; i < 11; i++)
        {
            await Task.Delay(20, ct).ConfigureAwait(false);
            if (PInvoke.GetClipboardSequenceNumber() != seqBefore)
            {
                break;
            }
        }

        // High #4: if clipboard did not change, nothing was selected or UIPI blocked Ctrl+C — never read stale clipboard!
        if (PInvoke.GetClipboardSequenceNumber() == seqBefore)
        {
            return null;
        }

        var captured = await clipboardReader.TryReadSnapshotAsync(requireNewSequence: false, ct).ConfigureAwait(false);

        // Restore prior clipboard text when we overwrote it
        if (priorText is not null)
        {
            await ClipboardPrivacyReader.TrySetUnicodeTextAsync(ownHwnd, priorText, ct).ConfigureAwait(false);
        }

        if (captured is null || captured.BlockedAsPrivate || string.IsNullOrWhiteSpace(captured.Text))
        {
            return null;
        }

        // PRD §6.11 Edge case: private browsing saves text without the link
        string? sourceUrl = isPrivateBrowser ? null : captured.SourceUrl;

        return new CapturedSelection(
            Text: captured.Text,
            SourceHwnd: HandleUtil.ToNint(fg),
            SourceWindowTitle: windowTitle,
            SourceProcessName: procName,
            SourceUrl: sourceUrl,
            IsPrivateBrowser: isPrivateBrowser);
    }

    /// <summary>
    /// Safe replace (AI-8): verifies target HWND is still valid and active before sending Ctrl+V.
    /// Otherwise copies the result to the clipboard so nothing is ever pasted into the wrong app!
    /// </summary>
    public static async Task<ReplaceResultKind> SafeReplaceSelectionAsync(
        nint ownHwnd,
        nint expectedTargetHwnd,
        string replacementText,
        ClipboardPrivacyReader clipboardReader,
        CancellationToken ct = default)
    {
        if (expectedTargetHwnd == 0 || !PInvoke.IsWindow(new HWND(expectedTargetHwnd)))
        {
            await ClipboardPrivacyReader.TrySetUnicodeTextAsync(ownHwnd, replacementText, ct).ConfigureAwait(false);
            return ReplaceResultKind.CopiedBecauseTargetClosed;
        }

        // Bring back the original window only if it's still alive; confirm foreground right before Ctrl+V
        PInvoke.SetForegroundWindow(new HWND(expectedTargetHwnd));
        await Task.Delay(60, ct).ConfigureAwait(false);

        var currentFg = PInvoke.GetForegroundWindow();
        if (HandleUtil.ToNint(currentFg) != expectedTargetHwnd)
        {
            await ClipboardPrivacyReader.TrySetUnicodeTextAsync(ownHwnd, replacementText, ct).ConfigureAwait(false);
            return ReplaceResultKind.CopiedBecauseFocusMoved;
        }

        using var suppress = clipboardReader.SuppressNotificationsScope();
        var prior = await clipboardReader.TryReadSnapshotAsync(requireNewSequence: false, ct).ConfigureAwait(false);
        string? priorText = prior is { BlockedAsPrivate: false } ? prior.Text : null;

        if (!await ClipboardPrivacyReader.TrySetUnicodeTextAsync(ownHwnd, replacementText, ct).ConfigureAwait(false))
        {
            return ReplaceResultKind.Failed;
        }

        // Double-check focus immediately prior to sending Ctrl+V (PRD §11 threat table)
        if (HandleUtil.ToNint(PInvoke.GetForegroundWindow()) != expectedTargetHwnd)
        {
            return ReplaceResultKind.CopiedBecauseFocusMoved;
        }

        SendCtrlChord(VkV);
        await Task.Delay(120, ct).ConfigureAwait(false);

        if (priorText is not null)
        {
            await ClipboardPrivacyReader.TrySetUnicodeTextAsync(ownHwnd, priorText, ct).ConfigureAwait(false);
        }

        return ReplaceResultKind.Replaced;
    }

    private static async Task WaitForModifiersReleasedAsync(CancellationToken ct)
    {
        const int vkMenu = 0x12;   // Alt
        const int vkShift = 0x10;  // Shift
        for (int i = 0; i < 10; i++)
        {
            bool altDown = (PInvoke.GetAsyncKeyState(vkMenu) & 0x8000) != 0;
            bool shiftDown = (PInvoke.GetAsyncKeyState(vkShift) & 0x8000) != 0;
            if (!altDown && !shiftDown) return;
            await Task.Delay(15, ct).ConfigureAwait(false);
        }
    }

    private static unsafe void SendCtrlChord(ushort vkKey)
    {
        Span<INPUT> inputs = stackalloc INPUT[4];
        inputs[0] = MakeKeyInput(VkControl, keyUp: false);
        inputs[1] = MakeKeyInput(vkKey, keyUp: false);
        inputs[2] = MakeKeyInput(vkKey, keyUp: true);
        inputs[3] = MakeKeyInput(VkControl, keyUp: true);
        fixed (INPUT* p = inputs)
        {
            PInvoke.SendInput(4, p, Marshal.SizeOf<INPUT>());
        }
    }

    private static INPUT MakeKeyInput(ushort vk, bool keyUp)
    {
        var input = new INPUT { type = INPUT_TYPE.INPUT_KEYBOARD };
        input.Anonymous.ki = new KEYBDINPUT
        {
            wVk = (VIRTUAL_KEY)vk,
            dwFlags = keyUp ? KEYBD_EVENT_FLAGS.KEYEVENTF_KEYUP : 0
        };
        return input;
    }

    private static unsafe string GetWindowTitle(HWND hwnd)
    {
        int len = PInvoke.GetWindowTextLength(hwnd);
        if (len <= 0) return string.Empty;
        var buf = new char[len + 1];
        fixed (char* ptr = buf)
        {
            int read = PInvoke.GetWindowText(hwnd, ptr, buf.Length);
            return read > 0 ? new string(ptr, 0, read) : string.Empty;
        }
    }

    private static unsafe string GetProcessName(HWND hwnd)
    {
        uint pid = 0;
        PInvoke.GetWindowThreadProcessId(hwnd, &pid);
        try
        {
            using var p = Process.GetProcessById((int)pid);
            return p.ProcessName;
        }
        catch
        {
            return "App";
        }
    }

    private static bool IsPrivateBrowsingTitle(string title) =>
        title.Contains("InPrivate", StringComparison.OrdinalIgnoreCase) ||
        title.Contains("Incognito", StringComparison.OrdinalIgnoreCase) ||
        title.Contains("Private Browsing", StringComparison.OrdinalIgnoreCase);
}
