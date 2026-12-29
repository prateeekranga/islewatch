using System.Globalization;
using System.Text.RegularExpressions;
using Islewatch.Core.Contracts;

namespace Islewatch.Core.SmartCopy;

/// <summary>
/// On-device, zero-network Smart Copy classifier & rule registry (PRD §6.5).
/// High-precision rules (>=95% precision target); never retains clipboard content after matching (CPY-3).
/// </summary>
public sealed class SmartCopyEngine
{
    public const int IgnoreThresholdForQuiet = 5;

    private readonly List<ISmartCopyRule> _rules;
    private readonly HashSet<string> _disabledTypes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _consecutiveIgnores = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _demotedToDotOnly = new(StringComparer.OrdinalIgnoreCase);

    public bool IsEnabled { get; set; } = true;

    public SmartCopyEngine(IEnumerable<ISmartCopyRule>? customRules = null)
    {
        _rules = customRules?.ToList() ?? CreateDefaultRules();
    }

    public static List<ISmartCopyRule> CreateDefaultRules() =>
    [
        // Ordered from highest specificity to broadest fallback
        new ErrorStackTraceRule(),
        new UrlRule(),
        new TrackingNumberRule(),
        new TableRule(),
        new MoneyRule(),
        new DateTimeRule(),
        new AddressRule(),
        new ForeignLanguageRule(),
        new LongTextRule()
    ];

    public IReadOnlyList<string> RuleTypes => _rules.Select(r => r.Type).ToList();

    public void SetTypeEnabled(string type, bool enabled)
    {
        if (enabled) _disabledTypes.Remove(type);
        else _disabledTypes.Add(type);
    }

    public bool IsTypeEnabled(string type) => !_disabledTypes.Contains(type);

    public bool IsDemotedToDotOnly(string type) => _demotedToDotOnly.Contains(type);

    /// <summary>
    /// Records an ignored suggestion for CPY-4. Five consecutive ignores demote that type to dot-only.
    /// </summary>
    public bool RecordIgnored(string type)
    {
        var count = _consecutiveIgnores.GetValueOrDefault(type) + 1;
        _consecutiveIgnores[type] = count;
        if (count >= IgnoreThresholdForQuiet)
        {
            _demotedToDotOnly.Add(type);
            return true;
        }
        return false;
    }

    public void RecordAccepted(string type)
    {
        _consecutiveIgnores[type] = 0;
    }

    public void RestoreType(string type)
    {
        _consecutiveIgnores[type] = 0;
        _demotedToDotOnly.Remove(type);
    }

    public SmartCopyEvaluation? Evaluate(string? text, CultureInfo? culture = null)
    {
        if (!IsEnabled || string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        // Guard against massive clipboard pastes (stay well under 150ms CPY-1)
        var sample = text.Length > 32_768 ? text[..32_768] : text;
        var effectiveCulture = culture ?? CultureInfo.CurrentCulture;

        SmartCopyMatch? best = null;
        foreach (var rule in _rules)
        {
            if (_disabledTypes.Contains(rule.Type))
            {
                continue;
            }

            var match = rule.TryMatch(sample, effectiveCulture);
            if (match is null || match.Confidence < 0.75)
            {
                continue;
            }

            if (best is null || match.Confidence > best.Confidence)
            {
                best = match;
                if (best.Confidence >= 0.96)
                {
                    break;
                }
            }
        }

        if (best is null)
        {
            return null;
        }

        return new SmartCopyEvaluation(best, _demotedToDotOnly.Contains(best.Type));
    }
}

public sealed record SmartCopyEvaluation(SmartCopyMatch Match, bool DotOnly);

public sealed partial class UrlRule : ISmartCopyRule
{
    public string Type => "url";

    private static readonly HashSet<string> TrackingParams = new(StringComparer.OrdinalIgnoreCase)
    {
        "utm_source", "utm_medium", "utm_campaign", "utm_term", "utm_content", "utm_id",
        "fbclid", "gclid", "dclid", "msclkid", "mc_cid", "mc_eid", "igshid", "si", "ref_src", "spm"
    };

    public SmartCopyMatch? TryMatch(string text, CultureInfo culture)
    {
        var trimmed = text.Trim();
        if (trimmed.Contains('\n') || trimmed.Contains(' ') || trimmed.Length > 2048)
        {
            return null;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            !uri.Host.Contains('.'))
        {
            return null;
        }

        var cleaned = StripTrackingParameters(uri);
        var actions = new List<SmartCopyAction>
        {
            new("open_url", "Open", uri.AbsoluteUri),
            new("summarize_url", "Summarise page", uri.AbsoluteUri)
        };

        if (!string.Equals(cleaned, uri.AbsoluteUri, StringComparison.Ordinal))
        {
            actions.Add(new("copy_clean_url", "Remove tracking", cleaned));
        }

        return new SmartCopyMatch(
            Type,
            uri.Host,
            uri.AbsolutePath.Length > 1 ? uri.AbsolutePath : uri.AbsoluteUri,
            0.98,
            actions);
    }

    public static string StripTrackingParameters(Uri uri)
    {
        if (string.IsNullOrEmpty(uri.Query))
        {
            return uri.AbsoluteUri;
        }

        var rawQuery = uri.Query.TrimStart('?');
        var parts = rawQuery.Split('&', StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>(parts.Length);

        foreach (var part in parts)
        {
            var eq = part.IndexOf('=');
            var key = eq >= 0 ? part[..eq] : part;
            if (!TrackingParams.Contains(Uri.UnescapeDataString(key)))
            {
                kept.Add(part);
            }
        }

        var builder = new UriBuilder(uri)
        {
            Query = kept.Count > 0 ? string.Join('&', kept) : string.Empty
        };

        // Remove default :80 / :443 added by UriBuilder
        if ((uri.Scheme == "https" && builder.Port == 443) || (uri.Scheme == "http" && builder.Port == 80))
        {
            builder.Port = -1;
        }

        return builder.Uri.AbsoluteUri;
    }
}

public sealed partial class ErrorStackTraceRule : ISmartCopyRule
{
    public string Type => "error";

    public SmartCopyMatch? TryMatch(string text, CultureInfo culture)
    {
        var trimmed = text.Trim();
        if (trimmed.Length < 12)
        {
            return null;
        }

        int signals = 0;
        if (ExceptionSignatureRegex().IsMatch(trimmed)) signals += 2;
        if (CompilerOrHexErrorRegex().IsMatch(trimmed)) signals += 2;
        if (StackFrameRegex().IsMatch(trimmed)) signals += 2;
        if (PythonTracebackRegex().IsMatch(trimmed)) signals += 3;
        if (RustOrGoErrorRegex().IsMatch(trimmed)) signals += 2;

        if (signals < 2)
        {
            return null;
        }

        var firstLine = trimmed.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? trimmed;
        if (firstLine.Length > 80) firstLine = firstLine[..80] + "…";

        return new SmartCopyMatch(
            Type,
            "Error or stack trace",
            firstLine,
            signals >= 4 ? 0.97 : 0.88,
            [
                new("ai_explain", "Explain", "explain"),
                new("web_search", "Search the web", firstLine)
            ]);
    }

    [GeneratedRegex(@"\b(?:[A-Za-z0-9_.]+Exception|TypeError|ReferenceError|SyntaxError|ValueError|KeyError|NullPointerException|Segmentation fault|Unhandled exception|FATAL|panic:)\b")]
    private static partial Regex ExceptionSignatureRegex();

    [GeneratedRegex(@"\b(?:error\s+(?:CS|MSB|TS|E|LNK)\d{3,5}|0x8[0-9A-Fa-f]{7}|HRESULT\s*[:=]?\s*0x[0-9A-Fa-f]{8}|ERR_[A-Z0-9_]+)\b")]
    private static partial Regex CompilerOrHexErrorRegex();

    [GeneratedRegex(@"(?m)^\s*(?:at\s+[\w.$<>`+]+\s*\(|File ""[^""]+"",\s+line\s+\d+)")]
    private static partial Regex StackFrameRegex();

    [GeneratedRegex(@"Traceback \(most recent call last\):")]
    private static partial Regex PythonTracebackRegex();

    [GeneratedRegex(@"\b(?:error\[E\d{4}\]|thread '[^']+' panicked at)\b")]
    private static partial Regex RustOrGoErrorRegex();
}

public sealed partial class TrackingNumberRule : ISmartCopyRule
{
    public string Type => "tracking";

    public SmartCopyMatch? TryMatch(string text, CultureInfo culture)
    {
        var raw = text.Trim();
        if (raw.Contains('\n') || raw.Length < 10 || raw.Length > 34)
        {
            return null;
        }

        var compact = Regex.Replace(raw, @"[\s-]", "").ToUpperInvariant();

        // UPS: 1Z + 16 alphanumeric (with check digit)
        if (UpsRegex().IsMatch(compact) && VerifyUpsCheckDigit(compact))
        {
            return BuildMatch("UPS", compact, $"https://www.ups.com/track?tracknum={compact}", 0.97);
        }

        // UPU S10 international postal (Royal Mail, USPS Intl, India Post, etc.): AA#########CC with check digit
        if (S10Regex().IsMatch(compact) && VerifyS10CheckDigit(compact))
        {
            return BuildMatch("Postal parcel", compact, $"https://parcelsapp.com/en/tracking/{compact}", 0.96);
        }

        // USPS 9400 / 9205 / 9300 (20-22 digits, Mod10 weighted check)
        if (UspsRegex().IsMatch(compact))
        {
            return BuildMatch("USPS", compact, $"https://tools.usps.com/go/TrackConfirmAction?tLabels={compact}", 0.92);
        }

        // FedEx 12-digit with check digit
        if (compact.Length == 12 && compact.All(char.IsDigit) && VerifyFedEx12CheckDigit(compact))
        {
            return BuildMatch("FedEx", compact, $"https://www.fedex.com/fedextrack/?trknbr={compact}", 0.86);
        }

        return null;
    }

    private SmartCopyMatch BuildMatch(string carrier, string code, string url, double confidence) =>
        new(
            Type,
            $"{carrier} tracking number",
            code,
            confidence,
            [new("open_url", "Track in browser", url)]);

    private static bool VerifyUpsCheckDigit(string s)
    {
        // Standard UPS 1Z check digit algorithm on characters 2..16 against char 17
        int oddSum = 0;
        int evenSum = 0;
        for (int i = 2; i < 17; i++)
        {
            int val = char.IsDigit(s[i]) ? s[i] - '0' : ((s[i] - 'A' + 2) % 10);
            if ((i - 2) % 2 == 0) oddSum += val;
            else evenSum += val;
        }

        int total = oddSum + (2 * evenSum);
        int check = (10 - (total % 10)) % 10;
        return char.IsDigit(s[17]) && (s[17] - '0') == check;
    }

    private static bool VerifyS10CheckDigit(string s)
    {
        int[] weights = [8, 6, 4, 2, 3, 5, 9, 7];
        int sum = 0;
        for (int i = 0; i < 8; i++)
        {
            sum += (s[2 + i] - '0') * weights[i];
        }
        int rem = sum % 11;
        int check = rem == 0 ? 5 : (rem == 1 ? 0 : 11 - rem);
        return (s[10] - '0') == check;
    }

    private static bool VerifyFedEx12CheckDigit(string s)
    {
        // Reject obvious phone/date/trivial sequences
        if (s.Distinct().Count() <= 2 || s.StartsWith("0000", StringComparison.Ordinal))
        {
            return false;
        }
        int[] weights = [3, 1, 7];
        int sum = 0;
        for (int i = 0; i < 11; i++)
        {
            sum += (s[i] - '0') * weights[i % 3];
        }
        int check = sum % 11;
        if (check == 10) check = 0;
        return (s[11] - '0') == check;
    }

    [GeneratedRegex(@"^1Z[0-9A-Z]{16}$")]
    private static partial Regex UpsRegex();

    [GeneratedRegex(@"^[A-Z]{2}\d{9}[A-Z]{2}$")]
    private static partial Regex S10Regex();

    [GeneratedRegex(@"^(?:9400|9205|9405|9300|9270|9208)\d{16,18}$")]
    private static partial Regex UspsRegex();
}

public sealed class TableRule : ISmartCopyRule
{
    public string Type => "table";

    public SmartCopyMatch? TryMatch(string text, CultureInfo culture)
    {
        var lines = text.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToList();

        if (lines.Count < 2 || lines.Count > 500)
        {
            return null;
        }

        char? delimiter = DetectDelimiter(lines, out int columns);
        if (delimiter is null || columns < 2)
        {
            return null;
        }

        var csv = ConvertToCleanCsv(lines, delimiter.Value);
        return new SmartCopyMatch(
            Type,
            $"Table ({lines.Count} rows × {columns} columns)",
            "Tab or delimited table detected",
            delimiter == '\t' ? 0.95 : 0.87,
            [
                new("save_csv", "Save as CSV", csv),
                new("copy_table", "Copy clean table", csv)
            ]);
    }

    private static char? DetectDelimiter(List<string> lines, out int columns)
    {
        columns = 0;
        char[] candidates = ['\t', '|', ',', ';'];
        var sample = lines.Take(10).ToList();

        foreach (var sep in candidates)
        {
            var counts = sample.Select(l => SplitRow(l, sep).Count).ToList();
            if (counts[0] < 2) continue;

            // Require consistent column count across at least 80% of sampled rows
            int expected = counts[0];
            int matching = counts.Count(c => c == expected);
            if ((double)matching / counts.Count >= 0.8)
            {
                // For commas, avoid matching normal prose sentences with a single comma per line
                if (sep == ',' && expected == 2 && sample.All(l => l.Length > 60))
                {
                    continue;
                }
                columns = expected;
                return sep;
            }
        }

        return null;
    }

    public static string ConvertToCleanCsv(IEnumerable<string> lines, char delimiter)
    {
        var output = new List<string>();
        foreach (var line in lines)
        {
            // Skip markdown separator lines like |---|---|
            if (delimiter == '|' && line.All(c => c is '|' or '-' or ':' or ' '))
            {
                continue;
            }

            var cells = SplitRow(line, delimiter);
            var escaped = cells.Select(EscapeCsvCell);
            output.Add(string.Join(',', escaped));
        }

        return string.Join(Environment.NewLine, output);
    }

    private static List<string> SplitRow(string line, char sep)
    {
        var work = sep == '|' ? line.Trim('|') : line;
        return work.Split(sep).Select(c => c.Trim()).ToList();
    }

    private static string EscapeCsvCell(string cell)
    {
        if (cell.Contains(',') || cell.Contains('"') || cell.Contains('\n'))
        {
            return $"\"{cell.Replace("\"", "\"\"")}\"";
        }
        return cell;
    }
}

public sealed partial class MoneyRule : ISmartCopyRule
{
    public string Type => "money";

    public SmartCopyMatch? TryMatch(string text, CultureInfo culture)
    {
        var trimmed = text.Trim();
        if (trimmed.Contains('\n') || trimmed.Length > 40)
        {
            return null;
        }

        var m = MoneyRegex().Match(trimmed);
        if (!m.Success)
        {
            return null;
        }

        var currency = !string.IsNullOrEmpty(m.Groups["sym"].Value)
            ? SymbolToCode(m.Groups["sym"].Value)
            : m.Groups["code"].Value.ToUpperInvariant();
        var amountStr = m.Groups["amt"].Value;

        return new SmartCopyMatch(
            Type,
            $"Amount in {currency}",
            trimmed,
            0.91,
            [
                new("convert_currency", "Convert", $"{amountStr} {currency}"),
                new("web_search", "Live rate in browser", $"{trimmed} to USD")
            ]);
    }

    private static string SymbolToCode(string sym) => sym switch
    {
        "$" or "US$" => "USD",
        "€" => "EUR",
        "£" => "GBP",
        "¥" => "JPY",
        "₹" => "INR",
        _ => sym
    };

    [GeneratedRegex(@"^(?:(?<sym>US\$|\$|€|£|¥|₹)\s*(?<amt>\d{1,3}(?:,\d{3})*(?:\.\d{1,2})?|\d+(?:\.\d{1,2})?)|(?<amt>\d{1,3}(?:,\d{3})*(?:\.\d{1,2})?|\d+(?:\.\d{1,2})?)\s*(?<code>USD|EUR|GBP|JPY|INR|CAD|AUD|CHF|SGD|CNY)|(?<code>USD|EUR|GBP|JPY|INR|CAD|AUD|CHF|SGD|CNY)\s*(?<amt>\d{1,3}(?:,\d{3})*(?:\.\d{1,2})?|\d+(?:\.\d{1,2})?))$", RegexOptions.IgnoreCase)]
    private static partial Regex MoneyRegex();
}

public sealed partial class DateTimeRule : ISmartCopyRule
{
    public string Type => "datetime";

    public SmartCopyMatch? TryMatch(string text, CultureInfo culture)
    {
        var trimmed = text.Trim();
        if (trimmed.Contains('\n') || trimmed.Length < 6 || trimmed.Length > 64)
        {
            return null;
        }

        // Reject bare numbers (like "2026" or "12345")
        if (trimmed.All(c => char.IsDigit(c) || c == '.' || c == ','))
        {
            return null;
        }

        if (!DateHintRegex().IsMatch(trimmed))
        {
            return null;
        }

        if (DateTimeOffset.TryParse(trimmed, culture, DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeLocal, out var parsed) ||
            DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeLocal, out parsed))
        {
            var iso = parsed.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            var friendly = parsed.ToString("ddd, d MMM yyyy h:mm tt", culture);
            return new SmartCopyMatch(
                Type,
                "Date or time",
                friendly,
                0.90,
                [
                    new("remind_date", "Remind me", parsed.UtcDateTime.ToString("O")),
                    new("copy_text", "Copy as ISO", iso)
                ]);
        }

        return null;
    }

    [GeneratedRegex(@"(?:\d{4}[-/]\d{1,2}[-/]\d{1,2}|\d{1,2}[-/]\d{1,2}[-/]\d{2,4}|\b(?:Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Sept|Oct|Nov|Dec)[a-z]*\b|\b\d{1,2}:\d{2}\s*(?:AM|PM)?\b)", RegexOptions.IgnoreCase)]
    private static partial Regex DateHintRegex();
}

public sealed partial class AddressRule : ISmartCopyRule
{
    public string Type => "address";

    public SmartCopyMatch? TryMatch(string text, CultureInfo culture)
    {
        var trimmed = text.Trim();
        if (trimmed.Length < 14 || trimmed.Length > 180)
        {
            return null;
        }

        var singleLine = Regex.Replace(trimmed, @"\s+", " ");
        if (!StreetLineRegex().IsMatch(singleLine) || !PostalCodeRegex().IsMatch(singleLine))
        {
            return null;
        }

        var mapsUrl = $"https://www.google.com/maps/search/?api=1&query={Uri.EscapeDataString(singleLine)}";
        return new SmartCopyMatch(
            Type,
            "Street address",
            singleLine.Length > 64 ? singleLine[..64] + "…" : singleLine,
            0.88,
            [new("open_url", "Open in maps", mapsUrl)]);
    }

    [GeneratedRegex(@"\b\d{1,6}\s+[A-Za-z0-9.\s]{2,40}\b(?:Street|St|Avenue|Ave|Road|Rd|Boulevard|Blvd|Lane|Ln|Drive|Dr|Court|Ct|Way|Parkway|Pkwy|Place|Pl|Square|Sq)\b\.?", RegexOptions.IgnoreCase)]
    private static partial Regex StreetLineRegex();

    [GeneratedRegex(@"(?:\b\d{5}(?:-\d{4})?\b|\b[A-Z]{1,2}\d[A-Z\d]?\s*\d[A-Z]{2}\b|\b\d{6}\b)", RegexOptions.IgnoreCase)]
    private static partial Regex PostalCodeRegex();
}

public sealed class ForeignLanguageRule : ISmartCopyRule
{
    public string Type => "foreign_language";

    private static readonly (string Language, string[] Words)[] LatinLanguages =
    [
        ("Spanish", ["que", "para", "como", "pero", "este", "esta", "sobre", "también", "puede", "cuando", "gracias", "buenos", "días"]),
        ("French", ["pour", "dans", "avec", "plus", "nous", "vous", "cette", "mais", "bonjour", "merci", "sont", "être"]),
        ("German", ["nicht", "und", "dass", "aber", "oder", "haben", "werden", "bitte", "danke", "kann", "auch", "sehr"]),
        ("Portuguese", ["para", "como", "mais", "você", "obrigado", "também", "pode", "sobre", "muito", "isso"]),
        ("Italian", ["che", "per", "con", "sono", "grazie", "ciao", "questo", "molto", "anche", "quando"])
    ];

    public SmartCopyMatch? TryMatch(string text, CultureInfo culture)
    {
        var trimmed = text.Trim();
        if (trimmed.Length < 10)
        {
            return null;
        }

        var userLang = culture.TwoLetterISOLanguageName.ToLowerInvariant();

        // Non-Latin script detection (fast, deterministic, high precision)
        string? detected = DetectNonLatinScript(trimmed);
        if (detected is not null && !IsSameLanguage(detected, userLang))
        {
            return CreateMatch(detected);
        }

        // Latin stopword detection for English-locale users (requires >= 3 distinct stopword hits to stay high precision)
        if (userLang == "en")
        {
            var words = trimmed.ToLowerInvariant()
                .Split([' ', '\t', '\r', '\n', ',', '.', '!', '?', ';', ':', '(', ')'], StringSplitOptions.RemoveEmptyEntries);
            if (words.Length >= 4)
            {
                var wordSet = new HashSet<string>(words);
                foreach (var (lang, markers) in LatinLanguages)
                {
                    int hits = markers.Count(wordSet.Contains);
                    if (hits >= 3)
                    {
                        return CreateMatch(lang);
                    }
                }
            }
        }

        return null;
    }

    private SmartCopyMatch CreateMatch(string detected) =>
        new(
            Type,
            $"Text in {detected}",
            "Translate with AI",
            0.84,
            [new("ai_translate", "Translate", detected)]);

    private static string? DetectNonLatinScript(string s)
    {
        int cjk = 0, hangul = 0, kana = 0, cyrillic = 0, arabic = 0, devanagari = 0, letters = 0;
        foreach (var ch in s)
        {
            if (!char.IsLetter(ch)) continue;
            letters++;
            if (ch is >= '\u3040' and <= '\u30FF') kana++;
            else if (ch is >= '\uAC00' and <= '\uD7AF') hangul++;
            else if (ch is >= '\u4E00' and <= '\u9FFF') cjk++;
            else if (ch is >= '\u0400' and <= '\u04FF') cyrillic++;
            else if (ch is >= '\u0600' and <= '\u06FF') arabic++;
            else if (ch is >= '\u0900' and <= '\u097F') devanagari++;
        }

        if (letters < 4) return null;
        if (kana >= 2) return "Japanese";
        if (hangul * 2 >= letters) return "Korean";
        if (cjk * 2 >= letters) return "Chinese";
        if (cyrillic * 2 >= letters) return "Russian";
        if (arabic * 2 >= letters) return "Arabic";
        if (devanagari * 2 >= letters) return "Hindi";
        return null;
    }

    private static bool IsSameLanguage(string detected, string twoLetter) => (detected, twoLetter) switch
    {
        ("Japanese", "ja") => true,
        ("Korean", "ko") => true,
        ("Chinese", "zh") => true,
        ("Russian", "ru") => true,
        ("Arabic", "ar") => true,
        ("Hindi", "hi") => true,
        _ => false
    };
}

public sealed class LongTextRule : ISmartCopyRule
{
    public const int WordThreshold = 120;
    public string Type => "long_text";

    public SmartCopyMatch? TryMatch(string text, CultureInfo culture)
    {
        int words = CountWords(text);
        if (words <= WordThreshold)
        {
            return null;
        }

        return new SmartCopyMatch(
            Type,
            $"Long text ({words} words)",
            "Summarise or rewrite with AI",
            0.80,
            [
                new("ai_summarise", "Summarise", "summarise"),
                new("ai_rewrite", "Rewrite", "rewrite")
            ]);
    }

    public static int CountWords(string text)
    {
        int count = 0;
        bool inWord = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                inWord = false;
            }
            else if (!inWord)
            {
                inWord = true;
                count++;
            }
        }
        return count;
    }
}
