using System.Text.RegularExpressions;

namespace Islewatch.Core.Tasks;

public sealed record ParsedTimerCommand(TimeSpan Duration, string Label);

/// <summary>
/// Parses natural timer commands like "10 min tea", "timer 25m standup", "1h 30m roast", "45s stretch" (PRD §6.3, RUN-2).
/// </summary>
public static partial class TimerParser
{
    public static ParsedTimerCommand? TryParse(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return null;
        }

        var trimmed = input.Trim();
        if (trimmed.StartsWith("timer ", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[6..].Trim();
        }

        var m = LeadingDurationRegex().Match(trimmed);
        if (!m.Success)
        {
            return null;
        }

        var duration = TimeSpan.Zero;
        var spanText = m.Value;
        foreach (Match part in DurationPartRegex().Matches(spanText))
        {
            if (!double.TryParse(part.Groups[1].Value, out var amount) || amount <= 0)
            {
                continue;
            }

            var unit = part.Groups[2].Value.ToLowerInvariant();
            duration += unit switch
            {
                "h" or "hr" or "hrs" or "hour" or "hours" => TimeSpan.FromHours(amount),
                "m" or "min" or "mins" or "minute" or "minutes" => TimeSpan.FromMinutes(amount),
                "s" or "sec" or "secs" or "second" or "seconds" => TimeSpan.FromSeconds(amount),
                _ => TimeSpan.Zero
            };
        }

        if (duration <= TimeSpan.Zero || duration > TimeSpan.FromDays(7))
        {
            return null;
        }

        var label = trimmed[m.Length..].Trim();
        if (string.IsNullOrWhiteSpace(label))
        {
            label = FormatDurationLabel(duration);
        }

        return new ParsedTimerCommand(duration, label);
    }

    private static string FormatDurationLabel(TimeSpan d)
    {
        if (d.TotalHours >= 1)
        {
            return d.Minutes > 0 ? $"{(int)d.TotalHours}h {d.Minutes}m timer" : $"{(int)d.TotalHours}h timer";
        }
        if (d.TotalMinutes >= 1)
        {
            return d.Seconds > 0 ? $"{(int)d.TotalMinutes}m {d.Seconds}s timer" : $"{(int)d.TotalMinutes} min timer";
        }
        return $"{(int)d.TotalSeconds}s timer";
    }

    [GeneratedRegex(@"^(?:(\d+(?:\.\d+)?)\s*(?:hours|hour|hrs|hr|h|minutes|minute|mins|min|m|seconds|second|secs|sec|s)\b\s*)+", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingDurationRegex();

    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s*(hours|hour|hrs|hr|h|minutes|minute|mins|min|m|seconds|second|secs|sec|s)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DurationPartRegex();
}
