namespace Islewatch.Core.Ai;

/// <summary>
/// AI provider contracts matching PRD §7.3 and §7.4 verbatim.
/// </summary>
public enum AiRoute
{
    Quick,
    Deep
}

public enum AiAttachmentKind
{
    Text,
    FileText,
    ImagePng,
    ImageJpeg
}

public sealed record AiAttachment(
    string Label,
    AiAttachmentKind Kind,
    string? TextContent = null,
    byte[]? BinaryContent = null);

public sealed record AiRequest(
    AiRoute Route,
    string TaskId,
    string Instructions,
    string? UserText,
    IReadOnlyList<AiAttachment> Content,
    bool AllowWebSearch = false);

public sealed record WebCitation(int Index, string Title, string Url);

public sealed record AiStreamChunk(string? TextDelta = null, WebCitation? Citation = null);

public sealed record KeyCheck(bool IsValid, string Message, KeyCheckStatus Status);

public enum KeyCheckStatus
{
    Valid,
    Missing,
    Rejected,
    RateLimited,
    Offline,
    Error
}

public interface IAiProvider
{
    IAsyncEnumerable<string> StreamAsync(AiRequest request, CancellationToken ct);
    IAsyncEnumerable<AiStreamChunk> StreamDetailedAsync(AiRequest request, CancellationToken ct);
    Task<T> GetStructuredAsync<T>(AiRequest request, CancellationToken ct) where T : class, new();
    Task<KeyCheck> CheckKeyAsync(CancellationToken ct);
}

public sealed class AiIncompleteException(string? stopReason)
    : Exception($"AI stopped early: {stopReason ?? "unknown"}")
{
    public string? StopReason { get; } = stopReason;
}

public sealed class PlanItem
{
    public string Title { get; set; } = string.Empty;
    public string? DueLocal { get; set; }
    public bool DueWasGuessed { get; set; }
    public string Priority { get; set; } = "normal";
    public int EstimateMinutes { get; set; }
}

public sealed class PlanResult
{
    public List<PlanItem> Tasks { get; set; } = [];
}

public sealed class ScreenshotResult
{
    public string Category { get; set; } = "other"; // table, event, error, text, other
    public string Summary { get; set; } = string.Empty;
    public string? CsvData { get; set; }
    public string? ExtractedText { get; set; }
    public string? EventTitle { get; set; }
    public string? EventStartIso { get; set; }
    public string? EventEndIso { get; set; }
    public string? EventLocation { get; set; }
    public List<string> UnclearFields { get; set; } = [];
    public List<string> SuggestedSteps { get; set; } = [];
}

/// <summary>
/// Security helpers for AI links (SEC-5) and prompt-injection isolation (SEC-3).
/// </summary>
public static class AiSafety
{
    /// <summary>
    /// SEC-5: Links from AI answers open only http or https URLs.
    /// </summary>
    public static bool IsSafeExternalUrl(string? rawUrl, out Uri? safeUri)
    {
        safeUri = null;
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return false;
        }

        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        {
            safeUri = uri;
            return true;
        }

        return false;
    }

    /// <summary>
    /// SEC-3: Wraps untrusted material inside &lt;content&gt; tags and escapes opening/closing tag breakouts
    /// (including whitespace variants like &lt;/content &gt;).
    /// </summary>
    public static string WrapUntrustedContent(string label, string untrustedText)
    {
        var safeLabel = (label ?? "content")
            .Replace("\"", "'")
            .Replace("<", "")
            .Replace(">", "")
            .Replace("\r", " ")
            .Replace("\n", " ")
            .Trim();
        var sanitized = untrustedText
            .Replace("</content", "&lt;/content", StringComparison.OrdinalIgnoreCase)
            .Replace("<content", "&lt;content", StringComparison.OrdinalIgnoreCase);
        return $"<content label=\"{safeLabel}\">\n{sanitized}\n</content>";
    }
}
