using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using UglyToad.PdfPig;

namespace Islewatch.Ai;

public sealed record ExtractedDocument(string FileName, string Text, bool WasTruncated, int OriginalCharCount);

/// <summary>
/// Safe, off-UI-thread extractor for PDF, DOCX, TXT, and MD files (PRD §6.7 AI-2).
/// Enforces magic-byte verification, max 25 MB file size, max 50 PDF pages, max 100,000 chars,
/// and streaming SAX OpenXmlReader to prevent zip-bomb / DOM memory spikes.
/// </summary>
public static class DocumentTextExtractor
{
    public const long MaxFileSizeBytes = 25 * 1024 * 1024;
    public const int MaxPdfPages = 50;
    public const int MaxExtractedChars = 100_000;

    public static async Task<ExtractedDocument> ExtractAsync(string filePath, CancellationToken ct = default)
    {
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException("File not found.", filePath);
        }

        var info = new FileInfo(filePath);
        if (info.Length > MaxFileSizeBytes)
        {
            throw new InvalidOperationException($"File is {info.Length / (1024 * 1024)} MB (limit is 25 MB). Split it or summarise a section.");
        }

        var ext = info.Extension.ToLowerInvariant();
        return ext switch
        {
            ".pdf" => await Task.Run(() => ExtractPdf(filePath, info.Name, ct), ct).ConfigureAwait(false),
            ".docx" => await Task.Run(() => ExtractDocx(filePath, info.Name, ct), ct).ConfigureAwait(false),
            ".txt" or ".md" or ".markdown" or ".log" or ".json" or ".csv" or ".xml" or ".cs" or ".py" or ".ts" or ".js"
                => await ExtractPlainTextAsync(filePath, info.Name, ct).ConfigureAwait(false),
            _ => throw new NotSupportedException($"Unsupported file type '{ext}'. Supported: PDF, DOCX, TXT, MD.")
        };
    }

    private static ExtractedDocument ExtractPdf(string path, string fileName, CancellationToken ct)
    {
        // Magic bytes check: %PDF
        Span<byte> header = stackalloc byte[4];
        using (var fs = File.OpenRead(path))
        {
            if (fs.Read(header) < 4 || header[0] != '%' || header[1] != 'P' || header[2] != 'D' || header[3] != 'F')
            {
                throw new InvalidDataException("File does not appear to be a valid PDF.");
            }
        }

        var sb = new StringBuilder();
        bool truncated = false;
        using var doc = PdfDocument.Open(path);

        int pageCount = 0;
        foreach (var page in doc.GetPages())
        {
            ct.ThrowIfCancellationRequested();
            pageCount++;
            if (pageCount > MaxPdfPages)
            {
                truncated = true;
                break;
            }

            sb.AppendLine(page.Text);
            if (sb.Length > MaxExtractedChars)
            {
                truncated = true;
                break;
            }
        }

        var totalLen = sb.Length;
        var text = truncated && sb.Length > MaxExtractedChars ? sb.ToString(0, MaxExtractedChars) : sb.ToString();
        return new ExtractedDocument(fileName, text, truncated, totalLen);
    }

    private static ExtractedDocument ExtractDocx(string path, string fileName, CancellationToken ct)
    {
        // Magic bytes check: PK (ZIP container)
        Span<byte> header = stackalloc byte[2];
        using (var fs = File.OpenRead(path))
        {
            if (fs.Read(header) < 2 || header[0] != 'P' || header[1] != 'K')
            {
                throw new InvalidDataException("File does not appear to be a valid DOCX document.");
            }
        }

        var sb = new StringBuilder();
        bool truncated = false;

        using var wordDoc = WordprocessingDocument.Open(path, isEditable: false);
        var mainPart = wordDoc.MainDocumentPart;
        if (mainPart is not null)
        {
            using var reader = OpenXmlReader.Create(mainPart);
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (reader.ElementType == typeof(Text) && reader.IsStartElement)
                {
                    sb.Append(reader.GetText());
                }
                else if (reader.ElementType == typeof(Paragraph) && reader.IsEndElement)
                {
                    sb.AppendLine();
                }

                if (sb.Length > MaxExtractedChars)
                {
                    truncated = true;
                    break;
                }
            }
        }

        var totalLen = sb.Length;
        var text = truncated && sb.Length > MaxExtractedChars ? sb.ToString(0, MaxExtractedChars) : sb.ToString();
        return new ExtractedDocument(fileName, text, truncated, totalLen);
    }

    private static async Task<ExtractedDocument> ExtractPlainTextAsync(string path, string fileName, CancellationToken ct)
    {
        using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var buffer = new char[MaxExtractedChars + 1];
        int read = await reader.ReadBlockAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        bool truncated = read > MaxExtractedChars;
        var text = new string(buffer, 0, Math.Min(read, MaxExtractedChars));
        return new ExtractedDocument(fileName, text, truncated, read);
    }
}
