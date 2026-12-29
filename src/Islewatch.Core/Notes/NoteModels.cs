using System.Text;
using System.Text.RegularExpressions;

namespace Islewatch.Core.Notes;

public enum NoteType
{
    Text,
    Checklist,
    Code,
    Source
}

public sealed record NoteStyle(
    string ColorHex = "#1E1E24",
    string FontFamily = "Segoe UI Variable",
    double FontSize = 13.0,
    double Opacity = 0.96)
{
    public static readonly IReadOnlyList<(string Name, string Hex)> Palette =
    [
        ("Obsidian", "#1E1E24"),
        ("Midnight", "#152238"),
        ("Forest", "#152B22"),
        ("Amber", "#312412"),
        ("Crimson", "#33161B"),
        ("Plum", "#271834"),
        ("Teal", "#122B30"),
        ("Slate", "#262930")
    ];
}

public sealed record NoteRecord(
    string Id,
    NoteType Type,
    string Title,
    string Body,
    string? Language,
    string? SourceTitle,
    string? SourceUrl,
    DateTimeOffset? SourceSavedUtc,
    string? Thoughts,
    NoteStyle Style,
    string? AttachApp,
    string? AttachTitleContains,
    DateTimeOffset? RemindUtc,
    bool IsTemplate,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc,
    DateTimeOffset? DeletedUtc,
    IReadOnlyList<string> Tags);

public sealed record NotePinRecord(
    string NoteId,
    string Monitor,
    double X,
    double Y,
    double Width,
    double Height,
    bool OnTop,
    bool Collapsed);

public sealed record NoteAttachmentRecord(
    string Id,
    string NoteId,
    string Path,
    bool IsSavedCopy);

public static class DefaultNoteTemplates
{
    public static IReadOnlyList<(string Title, NoteType Type, string Body, string[] Tags)> BuiltIn =>
    [
        (
            "Bug report",
            NoteType.Text,
            "## Summary\n\n## Steps to reproduce\n1. \n2. \n\n## Expected\n\n## Actual\n\n## Environment\n- Build:\n",
            ["bug", "template"]
        ),
        (
            "Code review",
            NoteType.Checklist,
            "- [ ] Correctness and edge cases\n- [ ] Threading and cancellation\n- [ ] Privacy and security checks\n- [ ] Tests cover the change\n- [ ] Naming and clarity\n",
            ["review", "template"]
        ),
        (
            "Research summary",
            NoteType.Source,
            "## Key findings\n- \n\n## Open questions\n- \n",
            ["research", "template"]
        ),
        (
            "Video script",
            NoteType.Text,
            "## Hook (0:00-0:15)\n\n## Main points\n1. \n2. \n3. \n\n## Call to action\n",
            ["video", "template"]
        )
    ];
}

/// <summary>
/// Detects accidental secrets/keys/passwords in sticky notes (PRD §6.11, DEV-3).
/// </summary>
public static partial class SecretDetector
{
    public sealed record SecretWarning(string Kind, string Message);

    public static SecretWarning? Inspect(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (PrivateKeyBlockRegex().IsMatch(text))
            return new("private_key", "This note looks like it contains a private key. Notes are not encrypted.");

        if (AnthropicKeyRegex().IsMatch(text) || OpenAiKeyRegex().IsMatch(text))
            return new("api_key", "This note looks like it contains an API key. Notes are not encrypted.");

        if (AwsKeyRegex().IsMatch(text))
            return new("aws_key", "This note looks like it contains an AWS access key. Notes are not encrypted.");

        if (GitHubTokenRegex().IsMatch(text) || SlackTokenRegex().IsMatch(text))
            return new("access_token", "This note looks like it contains an access token. Notes are not encrypted.");

        if (JwtRegex().IsMatch(text))
            return new("jwt", "This note looks like it contains a bearer/JWT token. Notes are not encrypted.");

        if (PasswordAssignmentRegex().IsMatch(text))
            return new("password", "This note looks like it contains a password or secret. Notes are not encrypted.");

        return null;
    }

    [GeneratedRegex(@"-----BEGIN (?:RSA |EC |OPENSSH |DSA )?PRIVATE KEY-----")]
    private static partial Regex PrivateKeyBlockRegex();

    [GeneratedRegex(@"\bsk-ant-[A-Za-z0-9_-]{20,}\b")]
    private static partial Regex AnthropicKeyRegex();

    [GeneratedRegex(@"\bsk-(?:proj-)?[A-Za-z0-9_-]{24,}\b")]
    private static partial Regex OpenAiKeyRegex();

    [GeneratedRegex(@"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b")]
    private static partial Regex AwsKeyRegex();

    [GeneratedRegex(@"\b(?:ghp_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{30,})\b")]
    private static partial Regex GitHubTokenRegex();

    [GeneratedRegex(@"\bxox[baprs]-[A-Za-z0-9-]{16,}\b")]
    private static partial Regex SlackTokenRegex();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{12,}\.eyJ[A-Za-z0-9_-]{12,}\.[A-Za-z0-9_-]{12,}\b")]
    private static partial Regex JwtRegex();

    [GeneratedRegex(@"(?i)\b(?:password|passwd|pwd|secret|api[_-]?key|connection[_-]?string|client[_-]?secret)\s*[:=]\s*['""]?[^\s'""]{6,}")]
    private static partial Regex PasswordAssignmentRegex();
}

/// <summary>
/// Fast on-device code classifier for pasted snippets (PRD §6.11, DEV-1).
/// </summary>
public static partial class CodeLanguageDetector
{
    public static (bool IsCode, string? Language) Detect(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length < 12)
        {
            return (false, null);
        }

        var t = text.Trim();

        // JSON object/array
        if ((t.StartsWith('{') && t.EndsWith('}')) || (t.StartsWith('[') && t.EndsWith(']')))
        {
            if (t.Contains("\":", StringComparison.Ordinal))
            {
                return (true, "json");
            }
        }

        // XML / HTML
        if (t.StartsWith('<') && t.EndsWith('>') && XmlTagRegex().IsMatch(t))
        {
            return (true, t.Contains("<html", StringComparison.OrdinalIgnoreCase) || t.Contains("<div", StringComparison.OrdinalIgnoreCase) ? "html" : "xml");
        }

        // SQL
        if (SqlRegex().IsMatch(t))
        {
            return (true, "sql");
        }

        // C#
        if (CSharpRegex().IsMatch(t))
        {
            return (true, "csharp");
        }

        // Python
        if (PythonRegex().IsMatch(t))
        {
            return (true, "python");
        }

        // Rust
        if (RustRegex().IsMatch(t))
        {
            return (true, "rust");
        }

        // TypeScript / JavaScript
        if (TsJsRegex().IsMatch(t))
        {
            return (true, t.Contains(": string", StringComparison.Ordinal) || t.Contains("interface ", StringComparison.Ordinal) ? "typescript" : "javascript");
        }

        // Shell / PowerShell
        if (ShellRegex().IsMatch(t))
        {
            return (true, t.Contains("Get-", StringComparison.Ordinal) || t.Contains("$env:", StringComparison.Ordinal) ? "powershell" : "bash");
        }

        return (false, null);
    }

    [GeneratedRegex(@"^<[A-Za-z!?][\s\S]*>$")]
    private static partial Regex XmlTagRegex();

    [GeneratedRegex(@"(?i)\b(?:SELECT\s+.+\s+FROM\s+|CREATE\s+TABLE\s+|INSERT\s+INTO\s+|UPDATE\s+\w+\s+SET\s+)")]
    private static partial Regex SqlRegex();

    [GeneratedRegex(@"\b(?:namespace\s+[\w.]+|public\s+(?:sealed\s+|static\s+|async\s+)?(?:class|record|struct|interface|void|Task)|using\s+System(?:\.|;))")]
    private static partial Regex CSharpRegex();

    [GeneratedRegex(@"(?m)^(?:def\s+\w+\s*\(|class\s+\w+(?:\([^)]*\))?:|from\s+[\w.]+\s+import\s+|import\s+\w+)")]
    private static partial Regex PythonRegex();

    [GeneratedRegex(@"\b(?:fn\s+\w+\s*\(|let\s+mut\s+|impl\s+\w+|pub\s+struct\s+|use\s+std::)")]
    private static partial Regex RustRegex();

    [GeneratedRegex(@"\b(?:const\s+\w+\s*=|function\s+\w+\s*\(|export\s+(?:default\s+|const\s+|function\s+|interface\s+)|import\s+.*\s+from\s+['""])")]
    private static partial Regex TsJsRegex();

    [GeneratedRegex(@"(?m)^(?:#!/bin/(?:ba)?sh|Get-[A-Z]\w+|\$env:|git\s+(?:checkout|commit|rebase|push|pull)|docker\s+(?:run|build|compose)|dotnet\s+(?:build|test|run))")]
    private static partial Regex ShellRegex();
}

/// <summary>
/// Exports one or many notes to Markdown files with sibling assets folder (PRD §6.11, NOTE-8).
/// </summary>
public static class MarkdownNoteExporter
{
    public static string RenderNoteMarkdown(NoteRecord note, IReadOnlyList<NoteAttachmentRecord>? attachments = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.AppendLine($"id: {note.Id}");
        sb.AppendLine($"type: {note.Type.ToString().ToLowerInvariant()}");
        if (!string.IsNullOrWhiteSpace(note.Title))
            sb.AppendLine($"title: \"{EscapeYaml(note.Title)}\"");
        if (note.Tags.Count > 0)
            sb.AppendLine($"tags: [{string.Join(", ", note.Tags.Select(t => $"\"{EscapeYaml(t)}\""))}]");
        if (!string.IsNullOrWhiteSpace(note.SourceUrl))
            sb.AppendLine($"source_url: \"{EscapeYaml(note.SourceUrl)}\"");
        if (!string.IsNullOrWhiteSpace(note.SourceTitle))
            sb.AppendLine($"source_title: \"{EscapeYaml(note.SourceTitle)}\"");
        sb.AppendLine($"created: {note.CreatedUtc:O}");
        sb.AppendLine($"updated: {note.UpdatedUtc:O}");
        sb.AppendLine("---");
        sb.AppendLine();

        if (!string.IsNullOrWhiteSpace(note.Title))
        {
            sb.Append("# ").AppendLine(note.Title);
            sb.AppendLine();
        }

        if (note.Type == NoteType.Code)
        {
            sb.Append("```").AppendLine(note.Language ?? string.Empty);
            sb.AppendLine(note.Body);
            sb.AppendLine("```");
        }
        else if (note.Type == NoteType.Source)
        {
            if (!string.IsNullOrWhiteSpace(note.SourceTitle) || !string.IsNullOrWhiteSpace(note.SourceUrl))
            {
                sb.Append("> Source: ");
                if (!string.IsNullOrWhiteSpace(note.SourceUrl))
                    sb.Append('[').Append(note.SourceTitle ?? note.SourceUrl).Append("](").Append(note.SourceUrl).AppendLine(")");
                else
                    sb.AppendLine(note.SourceTitle);
                sb.AppendLine();
            }

            sb.AppendLine(note.Body);
            if (!string.IsNullOrWhiteSpace(note.Thoughts))
            {
                sb.AppendLine();
                sb.AppendLine("## My thoughts");
                sb.AppendLine(note.Thoughts);
            }
        }
        else
        {
            sb.AppendLine(note.Body);
        }

        if (attachments is { Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("## Attachments");
            foreach (var att in attachments)
            {
                var fileName = Path.GetFileName(att.Path);
                sb.AppendLine($"![{fileName}](assets/{Uri.EscapeDataString(fileName)})");
            }
        }

        return sb.ToString();
    }

    public static async Task<string> ExportNoteToDirectoryAsync(
        NoteRecord note,
        string outputDirectory,
        IReadOnlyList<NoteAttachmentRecord>? attachments = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(outputDirectory);
        var safeName = SanitizeFileName(string.IsNullOrWhiteSpace(note.Title) ? $"note-{note.Id[..Math.Min(8, note.Id.Length)]}" : note.Title);
        var mdPath = Path.Combine(outputDirectory, $"{safeName}.md");
        if (File.Exists(mdPath))
        {
            mdPath = Path.Combine(outputDirectory, $"{safeName}-{note.Id[..Math.Min(6, note.Id.Length)]}.md");
        }

        if (attachments is { Count: > 0 })
        {
            var assetsDir = Path.Combine(outputDirectory, "assets");
            Directory.CreateDirectory(assetsDir);
            foreach (var att in attachments)
            {
                if (File.Exists(att.Path))
                {
                    var dest = Path.Combine(assetsDir, Path.GetFileName(att.Path));
                    if (!File.Exists(dest))
                    {
                        File.Copy(att.Path, dest, overwrite: false);
                    }
                }
            }
        }

        var markdown = RenderNoteMarkdown(note, attachments);
        await File.WriteAllTextAsync(mdPath, markdown, Encoding.UTF8, ct).ConfigureAwait(false);
        return mdPath;
    }

    public static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "note" : cleaned[..Math.Min(80, cleaned.Length)];
    }

    private static string EscapeYaml(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
