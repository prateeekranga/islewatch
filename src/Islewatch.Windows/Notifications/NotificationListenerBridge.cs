using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace Islewatch.Windows.Notifications;

public enum NotificationAccessState
{
    Allowed,
    Denied,
    Unspecified,
    Unsupported
}

public sealed record AppNotificationItem(
    uint NotificationId,
    string AppId,
    string AppName,
    string Title,
    string Body,
    DateTimeOffset ReceivedUtc);

/// <summary>
/// Wraps Windows UserNotificationListener (PRD §6.2 MSG-1..MSG-7).
/// Safely handles MSIX capability checks, revoked permissions returning empty lists [S4],
/// and dismiss propagation back to Windows Notification Centre (MSG-4).
/// </summary>
public sealed class NotificationListenerBridge : IDisposable
{
    private UserNotificationListener? _listener;
    private readonly string _ownAppId;

    public event Action<AppNotificationItem>? NotificationArrived;
    public event Action<uint>? NotificationRemoved;

    public NotificationListenerBridge(string ownAppId = "Islewatch")
    {
        _ownAppId = ownAppId;
    }

    public NotificationAccessState GetAccessState()
    {
        try
        {
            _listener ??= UserNotificationListener.Current;
            return MapAccess(_listener.GetAccessStatus());
        }
        catch
        {
            return NotificationAccessState.Unsupported;
        }
    }

    public async Task<NotificationAccessState> RequestAccessAsync()
    {
        try
        {
            _listener ??= UserNotificationListener.Current;
            var status = await _listener.RequestAccessAsync();
            var mapped = MapAccess(status);
            if (mapped == NotificationAccessState.Allowed)
            {
                HookListener();
            }
            return mapped;
        }
        catch
        {
            return NotificationAccessState.Unsupported;
        }
    }

    public void StartIfAllowed()
    {
        if (GetAccessState() == NotificationAccessState.Allowed)
        {
            HookListener();
        }
    }

    public async Task<IReadOnlyList<AppNotificationItem>> ListCurrentAsync()
    {
        if (GetAccessState() != NotificationAccessState.Allowed || _listener is null)
        {
            return [];
        }

        try
        {
            var raw = await _listener.GetNotificationsAsync(NotificationKinds.Toast);
            var list = new List<AppNotificationItem>(raw.Count);
            foreach (var n in raw)
            {
                var item = MapNotification(n);
                if (item is not null) list.Add(item);
            }
            return list;
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// MSG-4: Dismissing in the island removes it from Windows Notification Centre too.
    /// </summary>
    public void DismissInWindows(uint notificationId)
    {
        try
        {
            _listener?.RemoveNotification(notificationId);
        }
        catch { /* already dismissed */ }
    }

    private void HookListener()
    {
        if (_listener is null) return;
        try
        {
            _listener.NotificationChanged -= OnNotificationChanged;
            _listener.NotificationChanged += OnNotificationChanged;
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // PRD §9.1 [S7]: Unpackaged builds throw 0x80070490 (Element not found) on NotificationChanged.
            // Gracefully degrade when running unpackaged; works natively in MSIX packaged builds.
        }
    }

    private void OnNotificationChanged(UserNotificationListener sender, UserNotificationChangedEventArgs args)
    {
        try
        {
            if (args.ChangeKind == UserNotificationChangedKind.Removed)
            {
                NotificationRemoved?.Invoke(args.UserNotificationId);
                return;
            }

            var notif = sender.GetNotification(args.UserNotificationId);
            if (notif is null) return;

            var mapped = MapNotification(notif);
            if (mapped is not null)
            {
                NotificationArrived?.Invoke(mapped);
            }
        }
        catch
        {
            // Isolated per PRD §8.4
        }
    }

    private AppNotificationItem? MapNotification(UserNotification notif)
    {
        try
        {
            var appId = notif.AppInfo?.AppUserModelId ?? "Unknown";
            if (appId.Contains(_ownAppId, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var appName = notif.AppInfo?.DisplayInfo?.DisplayName ?? appId;
            var binding = notif.Notification?.Visual?.GetBinding(KnownNotificationBindings.ToastGeneric);
            var textElements = binding?.GetTextElements().ToList() ?? [];

            string title = textElements.Count > 0 ? textElements[0].Text : appName;
            string body = textElements.Count > 1
                ? string.Join(" — ", textElements.Skip(1).Select(t => t.Text).Where(s => !string.IsNullOrWhiteSpace(s)))
                : string.Empty;

            return new AppNotificationItem(
                NotificationId: notif.Id,
                AppId: appId,
                AppName: appName,
                Title: title,
                Body: body,
                ReceivedUtc: notif.CreationTime == default ? DateTimeOffset.UtcNow : notif.CreationTime);
        }
        catch
        {
            return null;
        }
    }

    private static NotificationAccessState MapAccess(UserNotificationListenerAccessStatus s) => s switch
    {
        UserNotificationListenerAccessStatus.Allowed => NotificationAccessState.Allowed,
        UserNotificationListenerAccessStatus.Denied => NotificationAccessState.Denied,
        _ => NotificationAccessState.Unspecified
    };

    public void Dispose()
    {
        if (_listener is not null)
        {
            _listener.NotificationChanged -= OnNotificationChanged;
        }
    }
}
