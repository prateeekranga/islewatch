using Islewatch.Core.Contracts;
using Islewatch.Core.Events;
using Islewatch.Windows.Media;

namespace Islewatch.Features.Media;

public sealed record SongChangeAlertPayload(
    string Title,
    string Artist,
    string AppName,
    string AccentHex,
    byte[]? ThumbnailBytes);

/// <summary>
/// Music feature implementing PRD §6.1 (MED-1..MED-5).
/// </summary>
public sealed class MediaFeature : IIslandFeature
{
    private readonly MediaSessionBridge _bridge = new();
    private IEventSink? _sink;

    public string Name => "Media";
    public bool ShowSongChangeAlerts { get; set; } = true;
    public MediaSessionSnapshot? Current => _bridge.LatestSnapshot;

    public event Action<MediaSessionSnapshot?>? SnapshotChanged;

    public MediaFeature()
    {
        _bridge.SnapshotChanged += snap => SnapshotChanged?.Invoke(snap);
        _bridge.TrackChanged += OnTrackChanged;
    }

    public async Task StartAsync(IEventSink sink, CancellationToken ct)
    {
        _sink = sink;
        await _bridge.StartAsync(ct).ConfigureAwait(false);

        // Keep feature task alive until cancelled so FeatureHost tracks status cleanly
        try
        {
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
    }

    public IReadOnlyList<(string SessionId, string DisplayName, bool IsCurrent)> ListPlayers() => _bridge.ListSessions();
    public Task SelectPlayerAsync(string sessionId) => _bridge.SelectSessionAsync(sessionId);
    public Task TogglePlayPauseAsync() => _bridge.TogglePlayPauseAsync();
    public Task NextAsync() => _bridge.NextAsync();
    public Task PreviousAsync() => _bridge.PreviousAsync();
    public Task SeekAsync(TimeSpan position) => _bridge.SeekAsync(position);

    private void OnTrackChanged(MediaSessionSnapshot snap)
    {
        if (!ShowSongChangeAlerts || _sink is null) return;

        _sink.Publish(new IslandEvent(
            Id: $"song:{Guid.NewGuid():N}",
            Source: snap.AppName,
            Priority: EventPriority.SongChange,
            ShowFor: TimeSpan.FromMilliseconds(2500), // MED-5: 2.5 seconds
            Payload: new SongChangeAlertPayload(
                snap.Title,
                snap.Artist,
                snap.AppName,
                snap.AccentColor.ToHex(),
                snap.ThumbnailBytes),
            At: DateTimeOffset.UtcNow));
    }

    public ValueTask DisposeAsync()
    {
        _bridge.Dispose();
        return ValueTask.CompletedTask;
    }
}
