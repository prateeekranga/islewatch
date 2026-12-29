using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Islewatch.Core.Theme;
using Windows.Graphics.Imaging;
using Windows.Media.Control;

namespace Islewatch.Windows.Media;

public sealed record MediaSessionSnapshot(
    string SessionId,
    string AppName,
    string Title,
    string Artist,
    bool IsPlaying,
    bool CanPlayPause,
    bool CanNext,
    bool CanPrevious,
    bool CanSeek,
    bool IsLiveStream,
    TimeSpan Position,
    TimeSpan Duration,
    DateTimeOffset PositionUpdatedUtc,
    byte[]? ThumbnailBytes,
    RgbColor AccentColor);

/// <summary>
/// GSMTC Windows media session bridge (PRD §6.1 MED-1..MED-5).
/// Debounces bursts, handles COMException gracefully when Spotify/Edge closes mid-song,
/// downscales cover art off-UI-thread to 64x64, and extracts a 4.5:1 WCAG-checked accent colour.
/// </summary>
public sealed class MediaSessionBridge : IDisposable
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _currentSession;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private string? _preferredSessionId;
    private string? _lastTrackKey;
    private string? _cachedArtTrackKey;
    private byte[]? _cachedThumbnailBytes;
    private RgbColor _cachedAccentColor = DesignTokens.AccentDefault;
    private IReadOnlyList<(string SessionId, string DisplayName, bool IsCurrent)> _cachedSessions = [];
    private CancellationTokenSource? _debounceCts;
    private bool _pendingTrackChange;
    private bool _disposed;
    private readonly object _gate = new();

    public event Action<MediaSessionSnapshot?>? SnapshotChanged;
    public event Action<MediaSessionSnapshot>? TrackChanged;

    public MediaSessionSnapshot? LatestSnapshot { get; private set; }

    public async Task StartAsync(CancellationToken ct = default)
    {
        _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        _manager.CurrentSessionChanged += OnCurrentSessionChanged;
        _manager.SessionsChanged += OnSessionsChanged;
        AttachSession(ResolveSession());
        await RefreshAsync(raiseTrackChange: false).ConfigureAwait(false);
    }

    public IReadOnlyList<(string SessionId, string DisplayName, bool IsCurrent)> ListSessions() =>
        Volatile.Read(ref _cachedSessions);

    public async Task SelectSessionAsync(string sessionId)
    {
        _preferredSessionId = sessionId;
        AttachSession(ResolveSession());
        await RefreshAsync(raiseTrackChange: false).ConfigureAwait(false);
    }

    public async Task TogglePlayPauseAsync()
    {
        try
        {
            if (_currentSession is not null)
                await _currentSession.TryTogglePlayPauseAsync();
        }
        catch (COMException) { /* player closed */ }
    }

    public async Task NextAsync()
    {
        try
        {
            if (_currentSession is not null)
                await _currentSession.TrySkipNextAsync();
        }
        catch (COMException) { }
    }

    public async Task PreviousAsync()
    {
        try
        {
            if (_currentSession is not null)
                await _currentSession.TrySkipPreviousAsync();
        }
        catch (COMException) { }
    }

    public async Task SeekAsync(TimeSpan position)
    {
        try
        {
            var snap = LatestSnapshot;
            var session = _currentSession;
            if (session is null || snap is null || !snap.CanSeek || snap.IsLiveStream) return;
            var timeline = session.GetTimelineProperties();
            var duration = timeline.EndTime - timeline.StartTime;
            if (duration <= TimeSpan.Zero) return;
            var clamped = TimeSpan.FromTicks(Math.Clamp(position.Ticks, 0, duration.Ticks));
            await session.TryChangePlaybackPositionAsync((timeline.StartTime + clamped).Ticks);
        }
        catch (COMException) { }
    }

    private GlobalSystemMediaTransportControlsSession? ResolveSession()
    {
        if (_manager is null) return null;
        try
        {
            if (!string.IsNullOrWhiteSpace(_preferredSessionId))
            {
                var preferred = _manager.GetSessions()
                    .FirstOrDefault(s => string.Equals(s.SourceAppUserModelId, _preferredSessionId, StringComparison.OrdinalIgnoreCase));
                if (preferred is not null) return preferred;
                _preferredSessionId = null;
            }
            return _manager.GetCurrentSession();
        }
        catch (COMException)
        {
            return null;
        }
    }

    private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args)
    {
        AttachSession(ResolveSession());
        ScheduleRefresh(raiseTrackChange: true);
    }

    private void OnSessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args)
    {
        AttachSession(ResolveSession());
        ScheduleRefresh(raiseTrackChange: false);
    }

    private void AttachSession(GlobalSystemMediaTransportControlsSession? next)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_currentSession, next)) return;

            if (_currentSession is not null)
            {
                try
                {
                    _currentSession.MediaPropertiesChanged -= OnMediaPropertiesChanged;
                    _currentSession.PlaybackInfoChanged -= OnPlaybackInfoChanged;
                    _currentSession.TimelinePropertiesChanged -= OnTimelinePropertiesChanged;
                }
                catch { /* stale COM proxy */ }
            }

            _currentSession = next;

            if (_currentSession is not null)
            {
                try
                {
                    _currentSession.MediaPropertiesChanged += OnMediaPropertiesChanged;
                    _currentSession.PlaybackInfoChanged += OnPlaybackInfoChanged;
                    _currentSession.TimelinePropertiesChanged += OnTimelinePropertiesChanged;
                }
                catch { /* stale COM proxy */ }
            }
        }
    }

    private void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args) =>
        ScheduleRefresh(raiseTrackChange: true);

    private void OnPlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args) =>
        ScheduleRefresh(raiseTrackChange: false);

    private void OnTimelinePropertiesChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args) =>
        ScheduleRefresh(raiseTrackChange: false);

    private void ScheduleRefresh(bool raiseTrackChange)
    {
        CancellationTokenSource cts;
        CancellationToken token;
        lock (_gate)
        {
            if (_disposed) return;
            // Accumulate track-change intent so rapid PlaybackInfo/Timeline bursts never swallow MED-5
            _pendingTrackChange |= raiseTrackChange;
            try { _debounceCts?.Cancel(); } catch (ObjectDisposedException) { }
            cts = new CancellationTokenSource();
            _debounceCts = cts;
            token = cts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(80, token).ConfigureAwait(false);
                bool notifyTrack;
                lock (_gate)
                {
                    if (_disposed || token.IsCancellationRequested) return;
                    notifyTrack = _pendingTrackChange;
                    _pendingTrackChange = false;
                }
                await RefreshAsync(notifyTrack).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            finally
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_debounceCts, cts)) _debounceCts = null;
                }
                cts.Dispose();
            }
        });
    }

    private async Task RefreshAsync(bool raiseTrackChange)
    {
        if (_disposed) return;
        try
        {
            if (!await _refreshLock.WaitAsync(0).ConfigureAwait(false))
            {
                await _refreshLock.WaitAsync().ConfigureAwait(false);
            }
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        try
        {
            if (_disposed) return;
            await RefreshCoreAsync(raiseTrackChange).ConfigureAwait(false);
        }
        finally
        {
            try { _refreshLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task RefreshCoreAsync(bool raiseTrackChange)
    {
        RefreshCachedSessionsOffUiThread();

        var session = _currentSession;
        if (session is null)
        {
            LatestSnapshot = null;
            _lastTrackKey = null;
            _cachedArtTrackKey = null;
            _cachedThumbnailBytes = null;
            SnapshotChanged?.Invoke(null);
            return;
        }

        try
        {
            var props = await session.TryGetMediaPropertiesAsync();
            var playback = session.GetPlaybackInfo();
            var timeline = session.GetTimelineProperties();

            var title = props?.Title?.Trim() ?? string.Empty;
            var artist = props?.Artist?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(title) && string.IsNullOrEmpty(artist))
            {
                LatestSnapshot = null;
                SnapshotChanged?.Invoke(null);
                return;
            }

            var trackKey = $"{session.SourceAppUserModelId}|{title}|{artist}";
            byte[]? thumbBytes;
            RgbColor accent;

            if (string.Equals(_cachedArtTrackKey, trackKey, StringComparison.Ordinal))
            {
                thumbBytes = _cachedThumbnailBytes;
                accent = _cachedAccentColor;
            }
            else
            {
                thumbBytes = null;
                accent = DesignTokens.AccentDefault;

                if (props?.Thumbnail is not null)
                {
                    try
                    {
                        using var stream = await props.Thumbnail.OpenReadAsync();
                        (thumbBytes, accent) = await DownscaleThumbnailAndAccentAsync(stream).ConfigureAwait(false);
                    }
                    catch { /* fallback to default accent */ }
                }

                _cachedArtTrackKey = trackKey;
                _cachedThumbnailBytes = thumbBytes;
                _cachedAccentColor = accent;
            }

            var duration = timeline.EndTime - timeline.StartTime;
            bool isLive = duration <= TimeSpan.Zero || duration > TimeSpan.FromHours(12);
            var controls = playback.Controls;

            var snapshot = new MediaSessionSnapshot(
                SessionId: session.SourceAppUserModelId,
                AppName: FriendlyAppName(session.SourceAppUserModelId),
                Title: title,
                Artist: artist,
                IsPlaying: playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                CanPlayPause: controls.IsPlayPauseToggleEnabled || controls.IsPlayEnabled || controls.IsPauseEnabled,
                CanNext: controls.IsNextEnabled,
                CanPrevious: controls.IsPreviousEnabled,
                CanSeek: controls.IsPlaybackPositionEnabled && !isLive,
                IsLiveStream: isLive,
                Position: timeline.Position - timeline.StartTime,
                Duration: isLive ? TimeSpan.Zero : duration,
                PositionUpdatedUtc: timeline.LastUpdatedTime == default ? DateTimeOffset.UtcNow : timeline.LastUpdatedTime,
                ThumbnailBytes: thumbBytes,
                AccentColor: accent);

            bool isNewTrack = _lastTrackKey is not null && !string.Equals(_lastTrackKey, trackKey, StringComparison.Ordinal);
            _lastTrackKey = trackKey;
            LatestSnapshot = snapshot;

            SnapshotChanged?.Invoke(snapshot);
            if (raiseTrackChange && isNewTrack && snapshot.IsPlaying)
            {
                TrackChanged?.Invoke(snapshot);
            }
        }
        catch (COMException)
        {
            LatestSnapshot = null;
            SnapshotChanged?.Invoke(null);
        }
    }

    /// <summary>
    /// Downscales cover art off-UI-thread to 64x64 PNG (~6 KB instead of 4 MB) and extracts WCAG-checked accent (PERF-5).
    /// </summary>
    private static async Task<(byte[]? ThumbPng, RgbColor Accent)> DownscaleThumbnailAndAccentAsync(
        global::Windows.Storage.Streams.IRandomAccessStream stream)
    {
        var decoder = await BitmapDecoder.CreateAsync(stream);
        const uint thumbSize = 64;
        var transform = new BitmapTransform { ScaledWidth = thumbSize, ScaledHeight = thumbSize };
        var pixelData = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            transform,
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage);

        var bytes = pixelData.DetachPixelData();
        long rSum = 0, gSum = 0, bSum = 0, count = 0;

        for (int i = 0; i + 3 < bytes.Length; i += 4)
        {
            byte b = bytes[i], g = bytes[i + 1], r = bytes[i + 2];
            int max = Math.Max(r, Math.Max(g, b));
            int min = Math.Min(r, Math.Min(g, b));
            if (max - min >= 36 && max >= 64)
            {
                rSum += r; gSum += g; bSum += b; count++;
            }
        }

        var accent = count == 0
            ? DesignTokens.AccentDefault
            : DesignTokens.EnsureAccentContrast(new RgbColor((byte)(rSum / count), (byte)(gSum / count), (byte)(bSum / count)));

        using var outStream = new global::Windows.Storage.Streams.InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outStream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, thumbSize, thumbSize, 96, 96, bytes);
        await encoder.FlushAsync();
        outStream.Seek(0);
        var pngBytes = new byte[outStream.Size];
        await outStream.ReadAsync(pngBytes.AsBuffer(), (uint)pngBytes.Length, global::Windows.Storage.Streams.InputStreamOptions.None);
        return (pngBytes, accent);
    }

    private static string FriendlyAppName(string aumid)
    {
        if (string.IsNullOrWhiteSpace(aumid)) return "Media";
        var lower = aumid.ToLowerInvariant();
        if (lower.Contains("spotify")) return "Spotify";
        if (lower.Contains("msedge")) return "Edge";
        if (lower.Contains("chrome")) return "Chrome";
        if (lower.Contains("firefox")) return "Firefox";
        if (lower.Contains("vlc")) return "VLC";
        if (lower.Contains("applemusic") || lower.Contains("itunes")) return "Apple Music";
        var bang = aumid.IndexOf('!');
        var head = bang > 0 ? aumid[..bang] : aumid;
        var dot = head.LastIndexOf('.');
        return dot >= 0 && dot + 1 < head.Length ? head[(dot + 1)..] : head;
    }

    private void RefreshCachedSessionsOffUiThread()
    {
        if (_manager is null)
        {
            Volatile.Write(ref _cachedSessions, []);
            return;
        }
        try
        {
            var currentId = _currentSession?.SourceAppUserModelId;
            var list = _manager.GetSessions()
                .Select(s => (s.SourceAppUserModelId, FriendlyAppName(s.SourceAppUserModelId),
                    string.Equals(s.SourceAppUserModelId, currentId, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            Volatile.Write(ref _cachedSessions, list);
        }
        catch (COMException)
        {
            Volatile.Write(ref _cachedSessions, []);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            try { _debounceCts?.Cancel(); } catch (ObjectDisposedException) { }
        }
        AttachSession(null);
        if (_manager is not null)
        {
            _manager.CurrentSessionChanged -= OnCurrentSessionChanged;
            _manager.SessionsChanged -= OnSessionsChanged;
        }
        // Wait briefly for any in-flight refresh before disposing semaphore
        if (_refreshLock.Wait(200))
        {
            _refreshLock.Release();
            _refreshLock.Dispose();
        }
    }
}
