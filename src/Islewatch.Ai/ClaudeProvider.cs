using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Helpers;
using Anthropic.Models.Beta.Messages;
using Anthropic.Services;
using Islewatch.Core.Ai;
using M = Anthropic.Models.Messages;

namespace Islewatch.Ai;

[JsonSerializable(typeof(PlanResult))]
[JsonSerializable(typeof(PlanItem))]
[JsonSerializable(typeof(ScreenshotResult))]
internal sealed partial class AiJsonContext : JsonSerializerContext;

/// <summary>
/// Anthropic Claude implementation of IAiProvider following PRD §7.1–§7.6:
/// - Quick route: claude-haiku-5-5 ($0.10/$0.50 per 1M tokens), Effort.Low
/// - Deep route: claude-opus-5-6 ($4/$20 per 1M tokens), Effort.Medium, web search tool + server-side fallback
/// - Auto-promotes prompts > 100,000 tokens from Quick to Deep (PRD §7.1)
/// - Reads web citations from structured reply citations (not model text)
/// - Treats any stop reason other than end_turn as AiIncompleteException (no duplicate retry loop)
/// </summary>
public sealed class ClaudeProvider : IAiProvider
{
    public const string QuickModelId = "claude-haiku-5-5";
    public const string DeepModelId = "claude-opus-5-6";
    public const int HaikuTokenThresholdChars = 350_000; // ~100k tokens

    private readonly Func<string?> _apiKeyResolver;
    private readonly Action<long, long, AiRoute, int>? _usageRecorder;
    private readonly object _clientGate = new();
    private string? _cachedKey;
    private AnthropicClient? _cachedClient;

    public ClaudeProvider(
        Func<string?> apiKeyResolver,
        Action<long, long, AiRoute, int>? usageRecorder = null)
    {
        _apiKeyResolver = apiKeyResolver;
        _usageRecorder = usageRecorder;
    }

    public ClaudeProvider(string apiKey) : this(() => apiKey) { }

    public async IAsyncEnumerable<string> StreamAsync(
        AiRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var chunk in StreamDetailedAsync(request, ct).ConfigureAwait(false))
        {
            if (!string.IsNullOrEmpty(chunk.TextDelta))
            {
                yield return chunk.TextDelta;
            }
        }
    }

    public async IAsyncEnumerable<AiStreamChunk> StreamDetailedAsync(
        AiRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var client = CreateClientOrThrow();
        var userPayload = PromptLibrary.ComposeUserPayload(request.UserText, request.Content);
        var hasImages = request.Content.Any(a => a.Kind is AiAttachmentKind.ImagePng or AiAttachmentKind.ImageJpeg);

        // PRD §7.1: prompts over ~100k tokens, web search, or images use Deep route
        var effectiveRoute = (request.Route == AiRoute.Deep ||
                              request.AllowWebSearch ||
                              hasImages ||
                              userPayload.Length > HaikuTokenThresholdChars)
            ? AiRoute.Deep
            : AiRoute.Quick;

        var systemPrompt = PromptLibrary.BuildSystemPrompt(request.Instructions);

        if (effectiveRoute == AiRoute.Quick)
        {
            var req = new M.MessageCreateParams
            {
                Model = QuickModelId,
                MaxTokens = 16_000,
                System = systemPrompt,
                OutputConfig = new M.OutputConfig { Effort = M.Effort.Low },
                Messages = [new M.UserMessageParam { Content = userPayload }],
            };

            var aggregator = new MessageContentAggregator();
            await foreach (var ev in client.Messages.CreateStreaming(req, ct).CollectAsync(aggregator).ConfigureAwait(false))
            {
                if (ev.TryPickContentBlockDelta(out var delta) && delta.Delta.TryPickText(out var textDelta))
                {
                    yield return new AiStreamChunk(TextDelta: textDelta.Text);
                }
            }

            var finalMsg = aggregator.Message();
            RecordUsage(finalMsg.Usage.InputTokens, finalMsg.Usage.OutputTokens, AiRoute.Quick, 0);
            EnsureComplete(finalMsg.StopReason?.Raw());
        }
        else
        {
            var betaReq = new MessageCreateParams
            {
                Model = DeepModelId,
                MaxTokens = 64_000,
                System = systemPrompt,
                Betas = ["server-side-fallback-2026-07-01"],
                Fallbacks = new Default(),
                OutputConfig = new BetaOutputConfig { Effort = Effort.Medium },
                Messages = [BuildBetaUserMessage(userPayload, request.Content)],
            };

            if (request.AllowWebSearch)
            {
                betaReq = betaReq with
                {
                    Tools = [new BetaToolUnion(new BetaWebSearchTool20260318 { MaxUses = 3 })]
                };
            }

            var aggregator = new BetaMessageContentAggregator();
            var seenCitationUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int citationCounter = 0;

            await foreach (var ev in client.Beta.Messages.CreateStreaming(betaReq, ct).CollectAsync(aggregator).ConfigureAwait(false))
            {
                if (ev.TryPickContentBlockDelta(out var delta))
                {
                    if (delta.Delta.TryPickText(out var textDelta))
                    {
                        yield return new AiStreamChunk(TextDelta: textDelta.Text);
                    }
                    else if (delta.Delta.TryPickCitations(out var citationDelta))
                    {
                        // Extract verified web citations directly from API citation payloads (PRD §7.4)
                        if (TryExtractWebCitation(citationDelta, seenCitationUrls, ref citationCounter, out var citation) && citation is not null)
                        {
                            yield return new AiStreamChunk(Citation: citation);
                        }
                    }
                }
            }

            var finalMsg = aggregator.Message();
            RecordUsage(finalMsg.Usage.InputTokens, finalMsg.Usage.OutputTokens, AiRoute.Deep, request.AllowWebSearch ? 1 : 0);
            EnsureComplete(finalMsg.StopReason?.Raw());
        }
    }

    public async Task<T> GetStructuredAsync<T>(AiRequest request, CancellationToken ct) where T : class, new()
    {
        var client = CreateClientOrThrow();
        var userPayload = PromptLibrary.ComposeUserPayload(request.UserText, request.Content);
        var hasImages = request.Content.Any(a => a.Kind is AiAttachmentKind.ImagePng or AiAttachmentKind.ImageJpeg);
        var systemPrompt = PromptLibrary.BuildSystemPrompt(request.Instructions);

        if (!hasImages && request.Route == AiRoute.Quick && userPayload.Length <= HaikuTokenThresholdChars)
        {
            var reply = await client.Messages.Create<T>(new M.MessageCreateParams
            {
                Model = QuickModelId,
                MaxTokens = 16_000,
                System = systemPrompt,
                Messages = [new M.UserMessageParam { Content = userPayload }],
            }, ct).ConfigureAwait(false);

            RecordUsage(reply.Usage.InputTokens, reply.Usage.OutputTokens, AiRoute.Quick, 0);
            EnsureComplete(reply.StopReason?.Raw());

            var parsed = reply.Content.Reverse().Select(b => b.Parsed()).OfType<T>().FirstOrDefault();
            if (parsed is not null)
            {
                return parsed;
            }

            throw new InvalidOperationException($"AI returned no structured {typeof(T).Name} payload.");
        }
        else
        {
            // Deep / multimodal structured extraction (e.g., Screenshot to something useful)
            var schemaHint = typeof(T) == typeof(ScreenshotResult)
                ? "Return ONLY valid JSON matching: {\"Category\":\"table|event|error|text|other\",\"Summary\":\"...\",\"CsvData\":null,\"ExtractedText\":null,\"EventTitle\":null,\"EventStartIso\":null,\"EventEndIso\":null,\"EventLocation\":null,\"UnclearFields\":[],\"SuggestedSteps\":[]}"
                : "Return ONLY valid JSON matching the requested schema.";

            var fullSystem = $"{systemPrompt}\n\n{schemaHint}";
            var betaReq = new MessageCreateParams
            {
                Model = DeepModelId,
                MaxTokens = 16_000,
                System = fullSystem,
                Betas = ["server-side-fallback-2026-07-01"],
                Fallbacks = new Default(),
                OutputConfig = new BetaOutputConfig { Effort = Effort.Medium },
                Messages = [BuildBetaUserMessage(userPayload, request.Content)],
            };

            var sb = new StringBuilder();
            var aggregator = new BetaMessageContentAggregator();
            await foreach (var ev in client.Beta.Messages.CreateStreaming(betaReq, ct).CollectAsync(aggregator).ConfigureAwait(false))
            {
                if (ev.TryPickContentBlockDelta(out var delta) && delta.Delta.TryPickText(out var textDelta))
                {
                    sb.Append(textDelta.Text);
                }
            }

            var finalMsg = aggregator.Message();
            RecordUsage(finalMsg.Usage.InputTokens, finalMsg.Usage.OutputTokens, AiRoute.Deep, 0);
            EnsureComplete(finalMsg.StopReason?.Raw());

            var json = ExtractJsonObject(sb.ToString());
            if (typeof(T) == typeof(ScreenshotResult))
            {
                var parsed = JsonSerializer.Deserialize(json, AiJsonContext.Default.ScreenshotResult);
                if (parsed is T typed) return typed;
            }
            else if (typeof(T) == typeof(PlanResult))
            {
                var parsed = JsonSerializer.Deserialize(json, AiJsonContext.Default.PlanResult);
                if (parsed is T typed) return typed;
            }

            throw new InvalidOperationException($"Could not parse structured {typeof(T).Name} response.");
        }
    }

    public async Task<KeyCheck> CheckKeyAsync(CancellationToken ct)
    {
        var key = _apiKeyResolver();
        if (string.IsNullOrWhiteSpace(key))
        {
            return new KeyCheck(false, "Add an AI key to use this.", KeyCheckStatus.Missing);
        }

        try
        {
            var client = new AnthropicClient { ApiKey = key.Trim() };
            var reply = await client.Messages.Create(new M.MessageCreateParams
            {
                Model = QuickModelId,
                MaxTokens = 16,
                Messages = [new M.UserMessageParam { Content = "Reply with OK." }],
            }, ct).ConfigureAwait(false);

            return new KeyCheck(true, "AI key verified and ready.", KeyCheckStatus.Valid);
        }
        catch (AnthropicUnauthorizedException)
        {
            return new KeyCheck(false, "Your AI key was not accepted. Check it in Settings.", KeyCheckStatus.Rejected);
        }
        catch (AnthropicRateLimitException)
        {
            return new KeyCheck(false, "Key is valid, but currently rate-limited or out of credit.", KeyCheckStatus.RateLimited);
        }
        catch (HttpRequestException)
        {
            return new KeyCheck(false, "You're offline. Search and tools on this PC still work.", KeyCheckStatus.Offline);
        }
        catch (Exception ex)
        {
            return new KeyCheck(false, MapFriendlyError(ex), KeyCheckStatus.Error);
        }
    }

    /// <summary>
    /// Maps exceptions to the plain, specific user-facing errors required by PRD §7.6.
    /// </summary>
    public static string MapFriendlyError(Exception ex) => ex switch
    {
        AiKeyMissingException => "Add an AI key to use this.",
        AnthropicUnauthorizedException => "Your AI key was not accepted. Open Settings to update it.",
        AnthropicRateLimitException => "Rate limited or out of credit. Wait a moment and try again.",
        AiIncompleteException inc when inc.StopReason == "refusal" => "The AI declined this request. Your text has been kept.",
        AiIncompleteException => "The AI stopped early. Partial text was kept — click Try again.",
        HttpRequestException => "You're offline. Search and tools on this PC still work.",
        OperationCanceledException => "Cancelled.",
        _ => "Something went wrong reaching the AI. Try again in a moment."
    };

    private AnthropicClient CreateClientOrThrow()
    {
        var key = _apiKeyResolver()?.Trim();
        if (string.IsNullOrWhiteSpace(key))
        {
            lock (_clientGate)
            {
                _cachedKey = null;
                _cachedClient = null;
            }
            throw new AiKeyMissingException();
        }
        lock (_clientGate)
        {
            if (_cachedClient is not null && string.Equals(_cachedKey, key, StringComparison.Ordinal))
            {
                return _cachedClient;
            }
            _cachedKey = key;
            _cachedClient = new AnthropicClient { ApiKey = key };
            return _cachedClient;
        }
    }

    private static BetaUserMessageParam BuildBetaUserMessage(string textPayload, IReadOnlyList<AiAttachment> attachments)
    {
        var images = attachments.Where(a => a.BinaryContent is { Length: > 0 } && a.Kind is AiAttachmentKind.ImagePng or AiAttachmentKind.ImageJpeg).ToList();
        if (images.Count == 0)
        {
            return new BetaUserMessageParam { Content = textPayload };
        }

        var blocks = new List<BetaContentBlockParam>();
        foreach (var img in images)
        {
            var mediaType = img.Kind == AiAttachmentKind.ImagePng ? "image/png" : "image/jpeg";
            blocks.Add(new BetaContentBlockParam(new BetaImageBlockParam
            {
                Source = new BetaImageBlockParamSource(new BetaBase64ImageSource
                {
                    Data = Convert.ToBase64String(img.BinaryContent!),
                    MediaType = mediaType
                })
            }));
        }

        if (!string.IsNullOrWhiteSpace(textPayload))
        {
            blocks.Add(new BetaContentBlockParam(new BetaTextBlockParam { Text = textPayload }));
        }

        return new BetaUserMessageParam { Content = blocks };
    }

    private static bool TryExtractWebCitation(
        BetaCitationsDelta citationDelta,
        HashSet<string> seenUrls,
        ref int counter,
        out WebCitation? webCitation)
    {
        webCitation = null;
        if (citationDelta.Citation.TryPickBetaCitationsWebSearchResultLocation(out var webLoc))
        {
            if (AiSafety.IsSafeExternalUrl(webLoc.Url, out var safeUri) && safeUri is not null && seenUrls.Add(safeUri.AbsoluteUri))
            {
                counter++;
                webCitation = new WebCitation(counter, string.IsNullOrWhiteSpace(webLoc.Title) ? safeUri.Host : webLoc.Title, safeUri.AbsoluteUri);
                return true;
            }
        }
        return false;
    }

    private void RecordUsage(long inputTokens, long outputTokens, AiRoute route, int webSearches)
    {
        _usageRecorder?.Invoke(inputTokens, outputTokens, route, webSearches);
    }

    private static void EnsureComplete(string? stopReason)
    {
        if (!string.Equals(stopReason, "end_turn", StringComparison.Ordinal))
        {
            throw new AiIncompleteException(stopReason);
        }
    }

    private static string ExtractJsonObject(string text)
    {
        var trimmed = text.Trim();
        var start = trimmed.IndexOf('{');
        var end = trimmed.LastIndexOf('}');
        return (start >= 0 && end > start) ? trimmed[start..(end + 1)] : trimmed;
    }
}

public sealed class AiKeyMissingException() : Exception("Add an AI key to use this.");
