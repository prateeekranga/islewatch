namespace Islewatch.Core.Events;

/// <summary>
/// Canonical event priorities (PRD §4.3). Lower numeric value wins.
/// </summary>
public static class EventPriority
{
    public const int WatchOrTimerFinished = 1;
    public const int UserRequestedResult = 2;
    public const int SmartCopySuggestion = 3;
    public const int AppMessage = 4;
    public const int SongChange = 5;
}

/// <summary>
/// An event published by a feature to be presented in the island (PRD §8.3).
/// </summary>
public sealed record IslandEvent(
    string Id,
    string Source,
    int Priority,
    TimeSpan ShowFor,
    object Payload,
    DateTimeOffset At,
    string? GroupKey = null);

/// <summary>
/// Payload emitted when >3 messages arrive from the same source within 10 seconds (PRD §4.3).
/// </summary>
public sealed record CoalescedMessagePayload(
    string AppName,
    string AppId,
    int Count,
    string SummaryText);
