using System.Globalization;
using System.Text;
using Islewatch.Core.Ai;

namespace Islewatch.Ai;

/// <summary>
/// High-level AI actions &amp; tools facade (PRD §6.7, §6.8, §7.1, §7.5).
/// </summary>
public sealed class AiService(IAiProvider provider)
{
    public IAiProvider Provider => provider;

    public IAsyncEnumerable<AiStreamChunk> AskAsync(
        string question,
        IReadOnlyList<AiAttachment>? attachments = null,
        bool useWebSearch = false,
        bool thinkHarder = false,
        CancellationToken ct = default)
    {
        var req = new AiRequest(
            Route: (useWebSearch || thinkHarder) ? AiRoute.Deep : AiRoute.Quick,
            TaskId: useWebSearch ? "web_answer" : "ask",
            Instructions: useWebSearch
                ? "Answer clearly and concisely using verified web sources."
                : "Answer clearly and concisely.",
            UserText: question,
            Content: attachments ?? [],
            AllowWebSearch: useWebSearch);
        return provider.StreamDetailedAsync(req, ct);
    }

    public IAsyncEnumerable<AiStreamChunk> SummariseAsync(
        string label,
        string text,
        CancellationToken ct = default)
    {
        var req = new AiRequest(
            Route: AiRoute.Quick,
            TaskId: "summarise",
            Instructions: PromptLibrary.Summarise(),
            UserText: null,
            Content: [new AiAttachment(label, AiAttachmentKind.Text, TextContent: text)]);
        return provider.StreamDetailedAsync(req, ct);
    }

    public IAsyncEnumerable<AiStreamChunk> RewriteAsync(
        string selectedText,
        string instruction,
        CancellationToken ct = default)
    {
        var req = new AiRequest(
            Route: AiRoute.Quick,
            TaskId: "rewrite",
            Instructions: PromptLibrary.Rewrite(instruction),
            UserText: null,
            Content: [new AiAttachment("Selected text", AiAttachmentKind.Text, TextContent: selectedText)]);
        return provider.StreamDetailedAsync(req, ct);
    }

    public IAsyncEnumerable<AiStreamChunk> TranslateAsync(
        string selectedText,
        string targetLanguage,
        CancellationToken ct = default)
    {
        var req = new AiRequest(
            Route: AiRoute.Quick,
            TaskId: "translate",
            Instructions: PromptLibrary.Translate(targetLanguage),
            UserText: null,
            Content: [new AiAttachment("Selected text", AiAttachmentKind.Text, TextContent: selectedText)]);
        return provider.StreamDetailedAsync(req, ct);
    }

    public IAsyncEnumerable<AiStreamChunk> ExplainAsync(
        string selectedText,
        CancellationToken ct = default)
    {
        var req = new AiRequest(
            Route: AiRoute.Quick,
            TaskId: "explain",
            Instructions: PromptLibrary.Explain(),
            UserText: null,
            Content: [new AiAttachment("Selected content", AiAttachmentKind.Text, TextContent: selectedText)]);
        return provider.StreamDetailedAsync(req, ct);
    }

    /// <summary>
    /// PRD §6.8: Reply for me — writes a reply in user's tone using up to 5 writing samples; never invents facts.
    /// </summary>
    public IAsyncEnumerable<AiStreamChunk> ReplyForMeAsync(
        string incomingMessage,
        string shortIntent,
        IReadOnlyList<string> writingSamples,
        CancellationToken ct = default)
    {
        var req = new AiRequest(
            Route: AiRoute.Quick,
            TaskId: "reply",
            Instructions: PromptLibrary.Reply(shortIntent, writingSamples),
            UserText: null,
            Content: [new AiAttachment("Incoming message", AiAttachmentKind.Text, TextContent: incomingMessage)]);
        return provider.StreamDetailedAsync(req, ct);
    }

    /// <summary>
    /// PRD §6.8: Brain dump to plan — returns typed tasks with optional guessed-date flags.
    /// </summary>
    public Task<PlanResult> BrainDumpToPlanAsync(string rawThoughts, CancellationToken ct = default)
    {
        var req = new AiRequest(
            Route: AiRoute.Quick,
            TaskId: "brain_dump",
            Instructions: PromptLibrary.BrainDump(DateTimeOffset.Now),
            UserText: null,
            Content: [new AiAttachment("Brain dump", AiAttachmentKind.Text, TextContent: rawThoughts)]);
        return provider.GetStructuredAsync<PlanResult>(req, ct);
    }

    /// <summary>
    /// PRD §6.8: Screenshot to something useful — classifies &amp; extracts table CSV, event ICS, error explanation, or text.
    /// </summary>
    public Task<ScreenshotResult> AnalyzeScreenshotAsync(byte[] pngBytes, string? userQuestion = null, CancellationToken ct = default)
    {
        var req = new AiRequest(
            Route: AiRoute.Deep,
            TaskId: "screenshot",
            Instructions: PromptLibrary.Screenshot(),
            UserText: userQuestion,
            Content: [new AiAttachment("Screenshot", AiAttachmentKind.ImagePng, BinaryContent: pngBytes)]);
        return provider.GetStructuredAsync<ScreenshotResult>(req, ct);
    }

    /// <summary>
    /// Builds an RFC 5545 .ics calendar file from a screenshot event extraction (PRD §6.8).
    /// </summary>
    public static string BuildIcsCalendar(ScreenshotResult ev)
    {
        var start = DateTimeOffset.TryParse(ev.EventStartIso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var s)
            ? s.UtcDateTime
            : DateTime.UtcNow.AddHours(1);
        var end = DateTimeOffset.TryParse(ev.EventEndIso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var e)
            ? e.UtcDateTime
            : start.AddHours(1);

        static string Esc(string? val) => (val ?? string.Empty)
            .Replace("\\", "\\\\")
            .Replace(";", "\\;")
            .Replace(",", "\\,")
            .Replace("\r\n", "\\n")
            .Replace("\n", "\\n");

        var sb = new StringBuilder();
        sb.AppendLine("BEGIN:VCALENDAR");
        sb.AppendLine("VERSION:2.0");
        sb.AppendLine("PRODID:-//Islewatch//Calendar//EN");
        sb.AppendLine("BEGIN:VEVENT");
        sb.AppendLine($"UID:{Guid.NewGuid():N}@islewatch");
        sb.AppendLine($"DTSTAMP:{DateTime.UtcNow:yyyyMMdd'T'HHmmss'Z'}");
        sb.AppendLine($"DTSTART:{start:yyyyMMdd'T'HHmmss'Z'}");
        sb.AppendLine($"DTEND:{end:yyyyMMdd'T'HHmmss'Z'}");
        sb.AppendLine($"SUMMARY:{Esc(string.IsNullOrWhiteSpace(ev.EventTitle) ? "Event" : ev.EventTitle)}");
        if (!string.IsNullOrWhiteSpace(ev.EventLocation))
        {
            sb.AppendLine($"LOCATION:{Esc(ev.EventLocation)}");
        }
        if (!string.IsNullOrWhiteSpace(ev.Summary))
        {
            sb.AppendLine($"DESCRIPTION:{Esc(ev.Summary)}");
        }
        sb.AppendLine("END:VEVENT");
        sb.AppendLine("END:VCALENDAR");
        return sb.ToString();
    }

    /// <summary>
    /// Computes estimated USD cost from token counts per PRD §7.1 rates.
    /// </summary>
    public static decimal EstimateCostUsd(long inputTokens, long outputTokens, AiRoute route, int webSearches = 0)
    {
        decimal inRate = route == AiRoute.Quick ? 0.10m : 4.00m;
        decimal outRate = route == AiRoute.Quick ? 0.50m : 20.00m;
        decimal tokenCost = (inputTokens * inRate / 1_000_000m) + (outputTokens * outRate / 1_000_000m);
        return tokenCost + (webSearches * 0.01m);
    }
}
