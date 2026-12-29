using Islewatch.Core.Contracts;
using Islewatch.Core.Events;
using Islewatch.Storage.Repositories;
using Islewatch.Windows.Notifications;

namespace Islewatch.Features.Messages;

public sealed record MessageAlertPayload(
    uint NotificationId,
    string AppId,
    string AppName,
    string Title,
    string Body,
    bool TextHidden);

/// <summary>
/// Notifications feature implementing PRD §6.2 (MSG-1..MSG-7) with per-app rules (show/quiet/never)
/// and "hide message text" privacy mode.
/// </summary>
public sealed class MessagesFeature : IIslandFeature
{
    private readonly NotificationListenerBridge _bridge;
    private readonly SettingsRepository _settings;
    private readonly Dictionary<string, string> _appModes = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<AppNotificationItem> _recent = [];
    private readonly object _gate = new();
    private IEventSink? _sink;

    public string Name => "Messages";
    public bool HideMessageText { get; set; }
    private int _quietUnreadCount;
    public int QuietUnreadCount => Volatile.Read(ref _quietUnreadCount);

    public event Action? MessagesUpdated;

    public MessagesFeature(SettingsRepository settings, string ownAppId = "Islewatch")
    {
        _settings = settings;
        _bridge = new NotificationListenerBridge(ownAppId);
        _bridge.NotificationArrived += OnNotificationArrived;
        _bridge.NotificationRemoved += OnNotificationRemoved;
    }

    public NotificationAccessState AccessState => _bridge.GetAccessState();

    public Task<NotificationAccessState> RequestAccessAsync() => _bridge.RequestAccessAsync();

    public IReadOnlyList<AppNotificationItem> GetActiveMessages()
    {
        lock (_gate) return _recent.ToList();
    }

    public async Task StartAsync(IEventSink sink, CancellationToken ct)
    {
        _sink = sink;
        HideMessageText = await _settings.GetBoolAsync("messages.hide_text", false, ct).ConfigureAwait(false);
        await ReloadRulesAsync(ct).ConfigureAwait(false);

        _bridge.StartIfAllowed();
        await RefreshFromWindowsAsync().ConfigureAwait(false);

        try
        {
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
    }

    public async Task ReloadRulesAsync(CancellationToken ct = default)
    {
        var rules = await _settings.ListAppRulesAsync(ct).ConfigureAwait(false);
        lock (_gate)
        {
            _appModes.Clear();
            foreach (var r in rules)
            {
                _appModes[r.AppId] = r.MessagesMode;
            }
        }
    }

    public async Task SetAppModeAsync(string appId, string mode, CancellationToken ct = default)
    {
        lock (_gate) _appModes[appId] = mode;
        var existingRules = await _settings.ListAppRulesAsync(ct).ConfigureAwait(false);
        var existing = existingRules.FirstOrDefault(r => string.Equals(r.AppId, appId, StringComparison.OrdinalIgnoreCase));
        await _settings.UpsertAppRuleAsync(new AppRuleRecord(appId, mode, existing?.ClipboardIgnored ?? false), ct).ConfigureAwait(false);
    }

    public async Task RefreshFromWindowsAsync()
    {
        var current = await _bridge.ListCurrentAsync().ConfigureAwait(false);
        lock (_gate)
        {
            _recent.Clear();
            _recent.AddRange(current.OrderByDescending(x => x.ReceivedUtc));
        }
        MessagesUpdated?.Invoke();
    }

    public void DismissMessage(uint notificationId)
    {
        _bridge.DismissInWindows(notificationId); // MSG-4
        lock (_gate) _recent.RemoveAll(x => x.NotificationId == notificationId);
        MessagesUpdated?.Invoke();
    }

    public void ClearQuietIndicator()
    {
        Interlocked.Exchange(ref _quietUnreadCount, 0);
        MessagesUpdated?.Invoke();
    }

    private void OnNotificationArrived(AppNotificationItem item)
    {
        string mode;
        lock (_gate)
        {
            _appModes.TryGetValue(item.AppId, out var found);
            mode = found ?? "show";
            _recent.RemoveAll(x => x.NotificationId == item.NotificationId);
            _recent.Insert(0, item);
            if (_recent.Count > 50) _recent.RemoveAt(_recent.Count - 1);
        }

        if (string.Equals(mode, "never", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (string.Equals(mode, "quiet", StringComparison.OrdinalIgnoreCase))
        {
            Interlocked.Increment(ref _quietUnreadCount);
            MessagesUpdated?.Invoke();
            return;
        }

        MessagesUpdated?.Invoke();
        _sink?.Publish(new IslandEvent(
            Id: $"msg:{item.NotificationId}",
            Source: item.AppName,
            Priority: EventPriority.AppMessage,
            ShowFor: TimeSpan.FromSeconds(5),
            Payload: new MessageAlertPayload(
                item.NotificationId,
                item.AppId,
                item.AppName,
                HideMessageText ? item.AppName : item.Title,
                HideMessageText ? "New notification" : item.Body,
                HideMessageText),
            At: item.ReceivedUtc,
            GroupKey: item.AppId)); // Enables PRD §4.3 >3-in-10s coalescing automatically
    }

    private void OnNotificationRemoved(uint id)
    {
        lock (_gate) _recent.RemoveAll(x => x.NotificationId == id);
        MessagesUpdated?.Invoke();
    }

    public ValueTask DisposeAsync()
    {
        _bridge.Dispose();
        return ValueTask.CompletedTask;
    }
}
