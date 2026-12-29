using System.Diagnostics;
using Islewatch.Core.Ai;
using Windows.ApplicationModel;

namespace Islewatch.Windows.Shell;

/// <summary>
/// Safe Windows launch helpers (URLs validated via SEC-5 http/https only, Explorer reveal, Settings deep links,
/// MSIX startup task state read/toggle per PRD §9.1).
/// </summary>
public static class WindowsShellHelper
{
    public static bool OpenSafeUrl(string url)
    {
        if (!AiSafety.IsSafeExternalUrl(url, out var uri) || uri is null)
        {
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool OpenMsSettingsUri(string msSettingsUri)
    {
        if (!msSettingsUri.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo(msSettingsUri) { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool OpenFileOrFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || (!File.Exists(path) && !Directory.Exists(path)))
        {
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool RevealInExplorer(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool LaunchAppByAumidOrPath(string target)
    {
        try
        {
            if (target.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", target) { UseShellExecute = true });
                return true;
            }
            if (target.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase))
            {
                return OpenMsSettingsUri(target);
            }
            // Raw MSIX / WinRT AUMID (e.g. "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App")
            if (target.Contains('!') && !File.Exists(target) && !Directory.Exists(target) && !target.Contains("://"))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{target}") { UseShellExecute = true });
                return true;
            }
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Reads true MSIX StartupTask state (PRD §9.1: user can turn it off in Windows Task Manager).
    /// </summary>
    public static async Task<bool> IsStartupEnabledAsync(string taskId = "IslewatchStartup")
    {
        try
        {
            var task = await StartupTask.GetAsync(taskId);
            return task.State is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<(bool Enabled, string StatusMessage)> SetStartupEnabledAsync(bool enable, string taskId = "IslewatchStartup")
    {
        try
        {
            var task = await StartupTask.GetAsync(taskId);
            if (!enable)
            {
                task.Disable();
                return (false, "Start with Windows turned off.");
            }

            var result = await task.RequestEnableAsync();
            return result switch
            {
                StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy => (true, "Starts automatically when you sign in."),
                StartupTaskState.DisabledByUser => (false, "Disabled in Windows Startup Apps. Turn it back on in Settings > Apps > Startup."),
                StartupTaskState.DisabledByPolicy => (false, "Managed by your organization's policy."),
                _ => (false, "Could not enable startup task.")
            };
        }
        catch
        {
            return (false, "Startup task requires the MSIX packaged build.");
        }
    }
}
