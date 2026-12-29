using System.Reflection;
using System.Text;
using Islewatch.Core.Ai;

namespace Islewatch.Ai;

/// <summary>
/// Loads versioned embedded prompt templates from src/Islewatch.Ai/Prompts/ (PRD §7.5)
/// and wraps all untrusted material inside &lt;content&gt; tags (SEC-3).
/// </summary>
public static class PromptLibrary
{
    private static readonly Assembly AssemblyRef = typeof(PromptLibrary).Assembly;

    public static string SystemBase => Load("system.txt");

    public static string BuildSystemPrompt(string taskPrompt) =>
        $"{SystemBase.Trim()}\n\n{taskPrompt.Trim()}";

    public static string Rewrite(string instruction) =>
        Load("rewrite.txt").Replace("{instruction}", instruction.Trim());

    public static string Summarise() => Load("summarise.txt");

    public static string Translate(string language) =>
        Load("translate.txt").Replace("{language}", language.Trim());

    public static string Explain() => Load("explain.txt");

    public static string Reply(string intent, IReadOnlyList<string> writingSamples)
    {
        var basePrompt = Load("reply.txt").Replace("{intent}", intent.Trim());
        if (writingSamples.Count == 0)
        {
            return basePrompt;
        }

        var sb = new StringBuilder(basePrompt).AppendLine().AppendLine("<samples>");
        for (int i = 0; i < Math.Min(5, writingSamples.Count); i++)
        {
            var sample = writingSamples[i]
                .Replace("</samples", "&lt;/samples", StringComparison.OrdinalIgnoreCase)
                .Replace("<samples", "&lt;samples", StringComparison.OrdinalIgnoreCase);
            sb.AppendLine($"Sample {i + 1}: {sample.Trim()}");
        }
        sb.AppendLine("</samples>");
        return sb.ToString();
    }

    public static string BrainDump(DateTimeOffset nowLocal) =>
        Load("brain_dump.txt")
            .Replace("{date}", nowLocal.ToString("yyyy-MM-dd (dddd)"))
            .Replace("{timezone}", TimeZoneInfo.Local.DisplayName);

    public static string Screenshot() => Load("screenshot.txt");

    public static string ComposeUserPayload(string? userText, IReadOnlyList<AiAttachment> attachments)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(userText))
        {
            sb.AppendLine(userText.Trim());
        }

        foreach (var att in attachments)
        {
            if (!string.IsNullOrWhiteSpace(att.TextContent))
            {
                if (sb.Length > 0) sb.AppendLine();
                sb.AppendLine(AiSafety.WrapUntrustedContent(att.Label, att.TextContent));
            }
        }

        return sb.ToString().Trim();
    }

    private static string Load(string fileName)
    {
        var resourceName = $"Islewatch.Ai.Prompts.{fileName}";
        using var stream = AssemblyRef.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded prompt resource: {resourceName}");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd().Trim();
    }
}
