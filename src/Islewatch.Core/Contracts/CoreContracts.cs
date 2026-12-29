using System.Globalization;
using Islewatch.Core.Events;

namespace Islewatch.Core.Contracts;

/// <summary>
/// Event sink for features reporting into the shell (PRD §8.3).
/// </summary>
public interface IEventSink
{
    void Publish(IslandEvent e);
}

/// <summary>
/// Isolated background feature hosted by the island (PRD §8.3, §8.4).
/// </summary>
public interface IIslandFeature : IAsyncDisposable
{
    string Name { get; }
    Task StartAsync(IEventSink sink, CancellationToken ct);
}

public enum SearchHitKind
{
    Application,
    File,
    Note,
    WindowsSetting,
    OpenWindow,
    Calculation,
    TimerCommand,
    WebSearch,
    AiAction
}

public sealed record SearchAction(string Id, string Label, string? ShortcutHint = null);

public sealed record SearchHit(
    string Id,
    string Title,
    string Subtitle,
    SearchHitKind Kind,
    string Target,
    double BaseScore = 0,
    string? IconGlyph = null,
    string? IconPath = null,
    IReadOnlyList<SearchAction>? Actions = null);

public interface ISearchSource
{
    string Name { get; }
    IAsyncEnumerable<SearchHit> SearchAsync(string query, CancellationToken ct);
}

public sealed record SmartCopyAction(string Id, string Label, string Argument);

public sealed record SmartCopyMatch(
    string Type,
    string Headline,
    string Detail,
    double Confidence,
    IReadOnlyList<SmartCopyAction> Actions);

public interface ISmartCopyRule
{
    string Type { get; }
    SmartCopyMatch? TryMatch(string text, CultureInfo culture);
}

/// <summary>
/// Secure credential store abstraction (PRD §9.1, SEC-2).
/// </summary>
public interface ISecretStore
{
    string? GetSecret(string key);
    void SetSecret(string key, string value);
    void DeleteSecret(string key);
    void DeleteAllSecrets();
}

/// <summary>
/// Privacy-safe logger interface (SEC-6: never log user text, window titles, file names, or keys).
/// </summary>
public interface IIslandLogger
{
    void Info(string component, string eventCode);
    void Warn(string component, string eventCode);
    void Error(string component, string eventCode, Exception? ex = null);
}
