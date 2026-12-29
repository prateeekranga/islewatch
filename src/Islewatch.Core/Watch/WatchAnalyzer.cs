using System.Globalization;
using System.Text.RegularExpressions;

namespace Islewatch.Core.Watch;

public enum WatchMode
{
    Progress,
    TextAppears,
    TextDisappears,
    AnyChange,
    Stuck
}

public enum WatchState
{
    Watching,
    LostSight,
    Finished,
    StuckAlert,
    Cancelled
}

public sealed record WatchConfig(
    string Id,
    string TargetAppName,
    WatchMode Mode,
    string? TargetText = null,
    TimeSpan? StuckThreshold = null,
    bool PlaySoundOnFinish = true,
    bool BringWindowToFrontOnFinish = false);

public sealed record GrayscaleFrame(int Width, int Height, byte[] Pixels, DateTimeOffset CapturedAtUtc);

public sealed record WatchReading(
    WatchState State,
    double? ProgressPercent,
    TimeSpan? EstimatedTimeLeft,
    string StatusLine,
    TimeSpan RecommendedNextInterval,
    bool TriggerAlert);

/// <summary>
/// Pure, deterministic Watch This evaluator implementing PRD §6.6 (WAT-1..WAT-8).
/// Operates solely on in-memory grayscale frames and OCR text so it runs at &lt;1% CPU
/// and can be unit tested against recorded frame sequences with zero Windows dependencies.
/// </summary>
public sealed partial class WatchSessionEvaluator
{
    public static readonly TimeSpan FastInterval = TimeSpan.FromMilliseconds(500);
    public static readonly TimeSpan SlowInterval = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan SlowdownAfterNoChange = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan DefaultStuckThreshold = TimeSpan.FromMinutes(3);
    public const int MinReadingsForEta = 5;

    private readonly WatchConfig _config;
    private readonly List<(DateTimeOffset At, double Percent)> _progressHistory = [];
    private GrayscaleFrame? _baselineFrame;
    private GrayscaleFrame? _lastChangedFrame;
    private DateTimeOffset _lastChangeUtc;
    private double? _lastPercent;
    private double? _trackedFilledLuma;
    private int _consecutiveFullReadings;
    private bool _stuckAlertRaised;

    public WatchSessionEvaluator(WatchConfig config, DateTimeOffset startedAtUtc)
    {
        _config = config;
        _lastChangeUtc = startedAtUtc;
    }

    public WatchConfig Config => _config;
    public WatchState CurrentState { get; private set; } = WatchState.Watching;

    /// <summary>
    /// Handles WAT-2: window minimized or closed immediately emits LostSight; resumes automatically when visible again.
    /// </summary>
    public WatchReading ReportWindowUnavailable()
    {
        var becameLost = CurrentState != WatchState.LostSight;
        CurrentState = WatchState.LostSight;
        return new WatchReading(
            WatchState.LostSight,
            _lastPercent,
            null,
            $"Lost sight of {_config.TargetAppName}",
            SlowInterval,
            TriggerAlert: becameLost);
    }

    public WatchReading EvaluateFrame(GrayscaleFrame frame, string? ocrText)
    {
        if (CurrentState is WatchState.Finished or WatchState.Cancelled)
        {
            return new WatchReading(CurrentState, _lastPercent, null, "Watch complete", SlowInterval, false);
        }

        if (CurrentState == WatchState.LostSight)
        {
            CurrentState = WatchState.Watching;
        }

        _baselineFrame ??= frame;
        _lastChangedFrame ??= frame;

        var diffFromLastChanged = ComputeMeanAbsoluteDifference(_lastChangedFrame, frame);
        bool visuallyChanged = diffFromLastChanged >= 6.0; // filters 1-2 LSB compression/cursor noise

        double? pct = ExtractPercentage(ocrText) ?? EstimateProgressBarFillWithHistory(frame);

        if (pct.HasValue)
        {
            if (!_lastPercent.HasValue || Math.Abs(pct.Value - _lastPercent.Value) >= 0.5)
            {
                _lastChangeUtc = frame.CapturedAtUtc;
                _lastChangedFrame = frame;
                _stuckAlertRaised = false;
                _progressHistory.Add((frame.CapturedAtUtc, pct.Value));
                if (_progressHistory.Count > 30) _progressHistory.RemoveAt(0);
            }
            _lastPercent = pct.Value;
        }
        else if (visuallyChanged)
        {
            _lastChangeUtc = frame.CapturedAtUtc;
            _lastChangedFrame = frame;
            _stuckAlertRaised = false;
        }

        var sinceChange = frame.CapturedAtUtc - _lastChangeUtc;
        var nextInterval = sinceChange >= SlowdownAfterNoChange ? SlowInterval : FastInterval;

        switch (_config.Mode)
        {
            case WatchMode.Progress:
                return EvaluateProgress(frame, pct, sinceChange, nextInterval);

            case WatchMode.TextAppears:
                if (!string.IsNullOrWhiteSpace(_config.TargetText) &&
                    !string.IsNullOrEmpty(ocrText) &&
                    ocrText.Contains(_config.TargetText, StringComparison.OrdinalIgnoreCase))
                {
                    CurrentState = WatchState.Finished;
                    return new WatchReading(WatchState.Finished, 100, TimeSpan.Zero, $"Found \"{_config.TargetText}\"", SlowInterval, true);
                }
                return new WatchReading(WatchState.Watching, null, null, $"Watching for \"{_config.TargetText}\"", nextInterval, false);

            case WatchMode.TextDisappears:
                if (!string.IsNullOrWhiteSpace(_config.TargetText) &&
                    (string.IsNullOrEmpty(ocrText) || !ocrText.Contains(_config.TargetText, StringComparison.OrdinalIgnoreCase)))
                {
                    CurrentState = WatchState.Finished;
                    return new WatchReading(WatchState.Finished, 100, TimeSpan.Zero, $"\"{_config.TargetText}\" cleared", SlowInterval, true);
                }
                return new WatchReading(WatchState.Watching, null, null, $"Watching \"{_config.TargetText}\"", nextInterval, false);

            case WatchMode.AnyChange:
                var diffFromStart = ComputeMeanAbsoluteDifference(_baselineFrame, frame);
                if (diffFromStart >= 18.0)
                {
                    CurrentState = WatchState.Finished;
                    return new WatchReading(WatchState.Finished, 100, TimeSpan.Zero, $"{_config.TargetAppName} changed", SlowInterval, true);
                }
                return new WatchReading(WatchState.Watching, null, null, $"Watching {_config.TargetAppName} for change", nextInterval, false);

            case WatchMode.Stuck:
                return EvaluateStuckOnly(sinceChange, nextInterval);

            default:
                return new WatchReading(WatchState.Watching, _lastPercent, null, "Watching", nextInterval, false);
        }
    }

    private WatchReading EvaluateProgress(GrayscaleFrame frame, double? pct, TimeSpan sinceChange, TimeSpan nextInterval)
    {
        // Require 2 consecutive >=99.5% readings (1 second) to prevent transient OCR glitches from false-finishing
        if (pct.HasValue && pct.Value >= 99.5)
        {
            _consecutiveFullReadings++;
            if (_consecutiveFullReadings >= 2)
            {
                CurrentState = WatchState.Finished;
                return new WatchReading(WatchState.Finished, 100, TimeSpan.Zero, $"{_config.TargetAppName} finished", SlowInterval, true);
            }
        }
        else
        {
            _consecutiveFullReadings = 0;
        }

        // Stuck check runs alongside Progress (PRD §6.6)
        var stuckLimit = _config.StuckThreshold ?? DefaultStuckThreshold;
        if (!_stuckAlertRaised && sinceChange >= stuckLimit && (_lastPercent ?? 0) < 99.5)
        {
            _stuckAlertRaised = true;
            CurrentState = WatchState.StuckAlert;
            var label = _lastPercent.HasValue
                ? $"{_config.TargetAppName} stuck at {_lastPercent.Value:0}%"
                : $"{_config.TargetAppName} appears stuck";
            return new WatchReading(WatchState.StuckAlert, _lastPercent, null, label, nextInterval, true);
        }

        CurrentState = WatchState.Watching;
        var eta = EstimateTimeRemaining();
        var status = _lastPercent.HasValue
            ? (eta.HasValue ? $"{_lastPercent.Value:0}% · ~{FormatEta(eta.Value)} left" : $"{_lastPercent.Value:0}%")
            : $"Watching {_config.TargetAppName}";

        return new WatchReading(WatchState.Watching, _lastPercent, eta, status, nextInterval, false);
    }

    private WatchReading EvaluateStuckOnly(TimeSpan sinceChange, TimeSpan nextInterval)
    {
        var stuckLimit = _config.StuckThreshold ?? DefaultStuckThreshold;
        if (!_stuckAlertRaised && sinceChange >= stuckLimit)
        {
            _stuckAlertRaised = true;
            CurrentState = WatchState.StuckAlert;
            return new WatchReading(WatchState.StuckAlert, null, null, $"{_config.TargetAppName} stopped changing", nextInterval, true);
        }

        CurrentState = WatchState.Watching;
        return new WatchReading(WatchState.Watching, null, null, $"Monitoring {_config.TargetAppName}", nextInterval, false);
    }

    /// <summary>
    /// Computes ETA once >= 5 progress readings exist (WAT-7).
    /// </summary>
    public TimeSpan? EstimateTimeRemaining()
    {
        if (_progressHistory.Count < MinReadingsForEta)
        {
            return null;
        }

        var first = _progressHistory[0];
        var last = _progressHistory[^1];
        var deltaPct = last.Percent - first.Percent;
        var deltaSec = (last.At - first.At).TotalSeconds;

        if (deltaPct <= 0.1 || deltaSec <= 1.0)
        {
            return null;
        }

        var ratePerSec = deltaPct / deltaSec;
        var remainingPct = Math.Max(0, 100.0 - last.Percent);
        var etaSeconds = remainingPct / ratePerSec;
        if (etaSeconds > 86_400 * 7) return null;
        return TimeSpan.FromSeconds(etaSeconds);
    }

    public static double? ExtractPercentage(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var m = PercentageRegex().Match(text);
        if (!m.Success)
        {
            return null;
        }

        if (double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) &&
            val is >= 0 and <= 100)
        {
            return val;
        }

        return null;
    }

    /// <summary>
    /// Instance-aware progress bar fill estimator that remembers the tracked filled-bar brightness so a
    /// visual-only bar that transitions from >=85% to uniformly filled (100%) completes reliably (High #6).
    /// </summary>
    private double? EstimateProgressBarFillWithHistory(GrayscaleFrame frame)
    {
        if (frame.Width < 20 || frame.Height < 4 || frame.Pixels.Length < frame.Width * frame.Height)
        {
            return null;
        }
        if ((double)frame.Width / frame.Height < 3.0)
        {
            return null;
        }

        int midRow = frame.Height / 2;
        int rowOffset = midRow * frame.Width;
        var row = frame.Pixels.AsSpan(rowOffset, frame.Width);

        double leftAvg = (row[1] + row[2] + row[3]) / 3.0;
        double rightAvg = (row[^2] + row[^3] + row[^4]) / 3.0;
        double contrast = Math.Abs(leftAvg - rightAvg);

        if (contrast < 25.0)
        {
            if (_lastPercent is >= 85.0 &&
                _trackedFilledLuma.HasValue &&
                Math.Abs(leftAvg - _trackedFilledLuma.Value) <= 18.0 &&
                Math.Abs(rightAvg - _trackedFilledLuma.Value) <= 18.0)
            {
                return 100.0;
            }
            return null;
        }

        var pct = EstimateProgressBarFill(frame);
        if (pct.HasValue && pct.Value >= 50.0)
        {
            _trackedFilledLuma = leftAvg;
        }
        return pct;
    }

    /// <summary>
    /// Estimates horizontal bar fill (0..100%) on a single-bar crop by comparing left/right brightness profiles.
    /// Returns null if the image does not resemble a monotonic horizontal progress bar (prevents false positives on video).
    /// </summary>
    public static double? EstimateProgressBarFill(GrayscaleFrame frame)
    {
        if (frame.Width < 20 || frame.Height < 4 || frame.Pixels.Length < frame.Width * frame.Height)
        {
            return null;
        }

        // Only treat narrow horizontal strips (aspect ratio >= 3:1) as progress bars to avoid false hits on videos
        if ((double)frame.Width / frame.Height < 3.0)
        {
            return null;
        }

        int midRow = frame.Height / 2;
        int rowOffset = midRow * frame.Width;
        var row = frame.Pixels.AsSpan(rowOffset, frame.Width);

        // Compute left-edge and right-edge reference luma
        double leftAvg = (row[1] + row[2] + row[3]) / 3.0;
        double rightAvg = (row[^2] + row[^3] + row[^4]) / 3.0;
        double contrast = Math.Abs(leftAvg - rightAvg);

        // Uniform bar (either 0% or 100%, cannot distinguish without contrast unless already tracked)
        if (contrast < 25.0)
        {
            return null;
        }

        double midpoint = (leftAvg + rightAvg) / 2.0;
        bool leftIsBrighter = leftAvg > rightAvg;

        int filledCols = 0;
        int transitions = 0;
        bool currentlyFilled = true;

        for (int x = 0; x < frame.Width; x++)
        {
            bool matchesLeft = leftIsBrighter ? row[x] >= midpoint : row[x] <= midpoint;
            if (matchesLeft != currentlyFilled)
            {
                transitions++;
                currentlyFilled = matchesLeft;
            }
            if (transitions == 0 && matchesLeft)
            {
                filledCols++;
            }
        }

        // A true progress bar has a single clean transition from filled -> unfilled
        if (transitions is < 1 or > 2)
        {
            return null;
        }

        return Math.Clamp((filledCols * 100.0) / frame.Width, 0, 100);
    }

    public static double ComputeMeanAbsoluteDifference(GrayscaleFrame a, GrayscaleFrame b)
    {
        int len = Math.Min(a.Pixels.Length, b.Pixels.Length);
        if (len == 0) return 0;

        long totalDiff = 0;
        for (int i = 0; i < len; i++)
        {
            totalDiff += Math.Abs(a.Pixels[i] - b.Pixels[i]);
        }

        return (double)totalDiff / len;
    }

    private static string FormatEta(TimeSpan eta)
    {
        if (eta.TotalHours >= 1) return $"{(int)eta.TotalHours}h {eta.Minutes}m";
        if (eta.TotalMinutes >= 1) return $"{(int)eta.TotalMinutes}m {eta.Seconds}s";
        return $"{Math.Max(1, (int)eta.TotalSeconds)}s";
    }

    [GeneratedRegex(@"\b(100(?:\.0+)?|\d{1,2}(?:\.\d{1,2})?)\s*%")]
    private static partial Regex PercentageRegex();
}
