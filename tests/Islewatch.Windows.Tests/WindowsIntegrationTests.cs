using Islewatch.Windows.Interop;
using Islewatch.Windows.Security;
using Islewatch.Windows.Shell;
using Xunit;

namespace Islewatch.Windows.Tests;

public sealed class WindowsIntegrationTests
{
    [Fact]
    public void MonitorService_EnumeratesAtLeastOneMonitor_AndComputesCenteredCanvas()
    {
        var monitors = MonitorService.GetMonitors();
        Assert.NotEmpty(monitors);

        var primary = MonitorService.ResolveTargetMonitor(MonitorSelectionMode.Primary);
        Assert.True(primary.WidthPx > 0);
        Assert.True(primary.HeightPx > 0);
        Assert.True(primary.DpiScale >= 1.0);

        var (x, y, w, h) = MonitorService.ComputeCanvasRectPx(primary, 760, 500, 6.0);
        Assert.True(w >= 760);
        Assert.True(h >= 500);
        Assert.True(y >= primary.TopPx);
        Assert.InRange(x, primary.LeftPx - 100, primary.LeftPx + primary.WidthPx);
    }

    [Fact]
    public void MonitorService_ClampsOffscreenPinnedNoteToVisibleMonitor()
    {
        var (cx, cy, mon) = MonitorService.ClampNotePosition("DISCONNECTED_MON_99", 99999, 99999, 300, 240);
        Assert.NotEqual("DISCONNECTED_MON_99", mon);
        Assert.True(cx < 99999);
        Assert.True(cy < 99999);
    }

    [Fact]
    public void GlobalHotkeyManager_ParsesValidShortcuts_AndRejectsInvalidOnes()
    {
        Assert.True(GlobalHotkeyManager.TryParseShortcut("Alt+Space", 1, "OpenCommand", out var b1));
        Assert.NotNull(b1);
        Assert.Equal(GlobalHotkeyManager.ModAlt, b1!.Modifiers);
        Assert.Equal(GlobalHotkeyManager.VkSpace, b1.VirtualKey);

        Assert.True(GlobalHotkeyManager.TryParseShortcut("Ctrl+Alt+W", 2, "WatchThis", out var b2));
        Assert.NotNull(b2);
        Assert.Equal(GlobalHotkeyManager.ModControl | GlobalHotkeyManager.ModAlt, b2!.Modifiers);

        Assert.False(GlobalHotkeyManager.TryParseShortcut("Space", 3, "Bad", out _));
        Assert.False(GlobalHotkeyManager.TryParseShortcut("Alt+UnknownKey", 4, "Bad", out _));
    }

    [Fact]
    public void WindowListService_EnumeratesWindowsWithoutThrowing()
    {
        var windows = WindowListService.ListOpenWindows();
        Assert.NotNull(windows);

        var svc = new WindowListService();
        var (cpu, mem) = svc.SampleTopProcesses(3);
        Assert.True(cpu.Count <= 3);
        Assert.True(mem.Count <= 3);
    }

    [Fact]
    public void PasswordVaultSecretStore_RoundTripsAndDeletesSecret()
    {
        var store = new PasswordVaultSecretStore();
        var key = $"test_key_{Guid.NewGuid():N}";
        try
        {
            store.SetSecret(key, "secret-value-123");
            Assert.Equal("secret-value-123", store.GetSecret(key));
            store.DeleteSecret(key);
            Assert.Null(store.GetSecret(key));
        }
        finally
        {
            store.DeleteSecret(key);
        }
    }

    [Fact]
    public void PasswordVaultSecretStore_MovesSecretFromFormerAppName()
    {
        const string formerResource = "IslandApp.Secrets";
        var key = $"test_key_{Guid.NewGuid():N}";
        var vault = new global::Windows.Security.Credentials.PasswordVault();
        var store = new PasswordVaultSecretStore();
        try
        {
            vault.Add(new global::Windows.Security.Credentials.PasswordCredential(formerResource, key, "from-before-rename"));

            Assert.Equal("from-before-rename", store.GetSecret(key));
            Assert.ThrowsAny<Exception>(() => vault.Retrieve(formerResource, key));
            Assert.Equal("from-before-rename", store.GetSecret(key));

            store.DeleteSecret(key);
            Assert.Null(store.GetSecret(key));
        }
        finally
        {
            store.DeleteSecret(key);
        }
    }

    [Fact]
    public void SingleInstanceManager_YieldsToRunningVersionWithFormerName()
    {
        using var formerVersion = new Mutex(initiallyOwned: true, @"Local\IslandApp.SingleInstance.Mutex.v1");
        using var current = new SingleInstanceManager();
        Assert.False(current.IsPrimaryInstance);
    }

    [Fact]
    public void WindowsShellHelper_RejectsUnsafeSchemesForExternalUrls()
    {
        Assert.False(WindowsShellHelper.OpenSafeUrl("javascript:alert(1)"));
        Assert.False(WindowsShellHelper.OpenSafeUrl("file:///C:/Windows/notepad.exe"));
        Assert.False(WindowsShellHelper.OpenMsSettingsUri("https://evil.example"));
    }

    [Fact]
    public async Task ScreenCaptureAndOcrService_ProducesOpaquePngAndValidOcrBuffer()
    {
        var png = await ScreenCaptureAndOcrService.CaptureScreenRectAsPngAsync(0, 0, 32, 32);
        Assert.NotNull(png);
        Assert.True(png!.Length > 64);

        // Decode PNG back and verify every pixel is opaque (alpha == 255), never transparent 0x00!
        using var stream = new global::Windows.Storage.Streams.InMemoryRandomAccessStream();
        await stream.WriteAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(png));
        stream.Seek(0);
        var decoder = await global::Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
        var pixelData = await decoder.GetPixelDataAsync(
            global::Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
            global::Windows.Graphics.Imaging.BitmapAlphaMode.Straight,
            new global::Windows.Graphics.Imaging.BitmapTransform(),
            global::Windows.Graphics.Imaging.ExifOrientationMode.IgnoreExifOrientation,
            global::Windows.Graphics.Imaging.ColorManagementMode.DoNotColorManage);
        var bytes = pixelData.DetachPixelData();
        Assert.Equal(32 * 32 * 4, bytes.Length);
        for (int i = 3; i < bytes.Length; i += 4)
        {
            Assert.Equal((byte)255, bytes[i]);
        }

        // Verify Windows.Media.Ocr accepts our BitmapAlphaMode.Ignore BGRA32 buffer without throwing
        var ocr = new ScreenCaptureAndOcrService();
        _ = await ocr.RecognizeTextAsync(bytes, 32, 32);
    }
}
