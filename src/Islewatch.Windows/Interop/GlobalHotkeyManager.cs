using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Input.KeyboardAndMouse;

namespace Islewatch.Windows.Interop;

public sealed record HotkeyBinding(
    int Id,
    string ActionName,
    uint Modifiers,
    uint VirtualKey,
    string DisplayText);

public sealed record HotkeyRegistrationResult(
    HotkeyBinding Binding,
    bool Succeeded,
    string? ConflictMessage = null);

/// <summary>
/// Global hotkey manager using RegisterHotKey/UnregisterHotKey (PRD §4.5, §9.1).
/// Never fails silently: reports exact conflict names for Settings.
/// Detects multiple keyboard layouts and suggests Ctrl+Alt defaults when Alt+Shift switches layouts.
/// </summary>
public sealed class GlobalHotkeyManager : IDisposable
{
    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModWin = 0x0008;
    public const uint ModNoRepeat = 0x4000;

    public const uint VkSpace = 0x20;
    public const uint VkW = 0x57;
    public const uint VkS = 0x53;
    public const uint VkN = 0x4E;
    public const uint VkC = 0x43;
    public const uint VkH = 0x48;

    private readonly HWND _hwnd;
    private readonly Dictionary<int, HotkeyBinding> _registered = [];

    public event Action<HotkeyBinding>? HotkeyPressed;

    public GlobalHotkeyManager(nint hwnd)
    {
        _hwnd = new HWND(hwnd);
    }

    public IReadOnlyCollection<HotkeyBinding> RegisteredBindings => _registered.Values;

    /// <summary>
    /// Detects whether Windows has multiple keyboard layouts installed (where Alt+Shift switches layout, PRD §4.5).
    /// </summary>
    public static unsafe bool HasMultipleKeyboardLayouts()
    {
        try
        {
            int count = PInvoke.GetKeyboardLayoutList(0, null);
            return count > 1;
        }
        catch
        {
            return false;
        }
    }

    public static IReadOnlyList<HotkeyBinding> CreateDefaultBindings(bool preferCtrlAlt = false)
    {
        uint secondaryMod = preferCtrlAlt ? (ModControl | ModAlt) : (ModAlt | ModShift);
        string prefix = preferCtrlAlt ? "Ctrl+Alt" : "Alt+Shift";

        return
        [
            new(1001, "OpenCommand", ModAlt, VkSpace, "Alt+Space"),
            new(1002, "ActOnSelection", secondaryMod, VkSpace, $"{prefix}+Space"),
            new(1003, "WatchThis", secondaryMod, VkW, $"{prefix}+W"),
            new(1004, "ScreenshotTool", secondaryMod, VkS, $"{prefix}+S"),
            new(1005, "NewStickyNote", secondaryMod, VkN, $"{prefix}+N"),
            new(1006, "SaveSelectionAsNote", secondaryMod, VkC, $"{prefix}+C"),
            new(1007, "TogglePinnedNotes", secondaryMod, VkH, $"{prefix}+H")
        ];
    }

    public HotkeyRegistrationResult Register(HotkeyBinding binding)
    {
        Unregister(binding.Id);

        bool ok = PInvoke.RegisterHotKey(
            _hwnd,
            binding.Id,
            (HOT_KEY_MODIFIERS)(binding.Modifiers | ModNoRepeat),
            binding.VirtualKey);

        if (ok)
        {
            _registered[binding.Id] = binding;
            return new HotkeyRegistrationResult(binding, true);
        }

        return new HotkeyRegistrationResult(
            binding,
            false,
            $"Shortcut {binding.DisplayText} for {binding.ActionName} is already used by another app. Choose another in Settings.");
    }

    public HotkeyRegistrationResult RegisterWithFallbacks(HotkeyBinding primary, IEnumerable<HotkeyBinding> fallbacks)
    {
        var primaryResult = Register(primary);
        if (primaryResult.Succeeded)
        {
            return primaryResult;
        }

        foreach (var fb in fallbacks)
        {
            if (_registered.Values.Any(existing => existing.Modifiers == fb.Modifiers && existing.VirtualKey == fb.VirtualKey))
            {
                continue;
            }

            var fallbackResult = Register(fb);
            if (fallbackResult.Succeeded)
            {
                return new HotkeyRegistrationResult(
                    fb,
                    true,
                    $"{primary.DisplayText} is used by another app — active as {fb.DisplayText}.");
            }
        }

        return primaryResult;
    }

    public static IReadOnlyList<HotkeyBinding> CreateFallbackCandidates(HotkeyBinding binding)
    {
        var key = ExtractKeyLabel(binding.DisplayText);
        if (binding.ActionName == "OpenCommand")
        {
            return
            [
                binding with { Modifiers = ModControl | ModAlt, VirtualKey = VkSpace, DisplayText = "Ctrl+Alt+Space" },
                binding with { Modifiers = ModAlt | ModShift, VirtualKey = VkSpace, DisplayText = "Alt+Shift+Space" },
                binding with { Modifiers = ModControl | ModShift, VirtualKey = VkSpace, DisplayText = "Ctrl+Shift+Space" },
                binding with { Modifiers = ModControl | ModAlt, VirtualKey = 'K', DisplayText = "Ctrl+Alt+K" }
            ];
        }

        if (binding.ActionName == "ActOnSelection")
        {
            return
            [
                binding with { Modifiers = ModControl | ModAlt, VirtualKey = 'A', DisplayText = "Ctrl+Alt+A" },
                binding with { Modifiers = ModControl | ModShift, VirtualKey = 'A', DisplayText = "Ctrl+Shift+A" }
            ];
        }

        if (binding.Modifiers == (ModAlt | ModShift))
        {
            return
            [
                binding with { Modifiers = ModControl | ModAlt, DisplayText = $"Ctrl+Alt+{key}" },
                binding with { Modifiers = ModControl | ModShift, DisplayText = $"Ctrl+Shift+{key}" }
            ];
        }

        return [];
    }

    private static string ExtractKeyLabel(string displayText)
    {
        var idx = displayText.LastIndexOf('+');
        return idx >= 0 && idx + 1 < displayText.Length ? displayText[(idx + 1)..] : displayText;
    }

    public IReadOnlyList<HotkeyRegistrationResult> RegisterAll(IEnumerable<HotkeyBinding> bindings) =>
        bindings.Select(Register).ToList();

    public void Unregister(int id)
    {
        if (_registered.Remove(id))
        {
            PInvoke.UnregisterHotKey(_hwnd, id);
        }
    }

    public bool TryHandleWmHotKey(nint wParam)
    {
        int id = (int)wParam;
        if (_registered.TryGetValue(id, out var binding))
        {
            HotkeyPressed?.Invoke(binding);
            return true;
        }
        return false;
    }

    public static bool TryParseShortcut(string text, int id, string actionName, out HotkeyBinding? binding)
    {
        binding = null;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2) return false;

        uint mods = 0;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].ToLowerInvariant())
            {
                case "alt": mods |= ModAlt; break;
                case "ctrl": case "control": mods |= ModControl; break;
                case "shift": mods |= ModShift; break;
                case "win": case "windows": mods |= ModWin; break;
                default: return false;
            }
        }

        if (mods == 0) return false;

        var keyPart = parts[^1].ToUpperInvariant();
        uint vk = keyPart switch
        {
            "SPACE" => VkSpace,
            _ when keyPart.Length == 1 && char.IsAsciiLetterOrDigit(keyPart[0]) => keyPart[0],
            _ when keyPart.StartsWith('F') && int.TryParse(keyPart[1..], out var fn) && fn is >= 1 and <= 12 => (uint)(0x6F + fn),
            _ => 0
        };

        if (vk == 0) return false;

        binding = new HotkeyBinding(id, actionName, mods, vk, text.Trim());
        return true;
    }

    public void Dispose()
    {
        foreach (var id in _registered.Keys.ToList())
        {
            PInvoke.UnregisterHotKey(_hwnd, id);
        }
        _registered.Clear();
    }
}
