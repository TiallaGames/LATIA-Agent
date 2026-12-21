using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace LLATIA.Agent.Tools;

public sealed record DocumentExtractionResult(
    string Text,
    string Format,
    bool HasCoverageWarning = false,
    IReadOnlyList<int>? TextlessPages = null);

public class DocumentExtractionException : Exception
{
    public DocumentExtractionException(string message)
        : base(message)
    {
    }

    public DocumentExtractionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

public sealed class DocumentNeedsOcrException : DocumentExtractionException
{
    public DocumentNeedsOcrException(int totalPages, IReadOnlyList<int> pages)
        : base($"PDF has no extractable text on {totalPages:N0} page(s); OCR or page-image analysis is required.")
    {
        if (totalPages <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalPages));
        }
        ArgumentNullException.ThrowIfNull(pages);

        var normalizedPages = pages
            .Where(page => page >= 1 && page <= totalPages)
            .Distinct()
            .Order()
            .ToArray();
        if (normalizedPages.Length == 0)
        {
            throw new ArgumentException("At least one valid PDF page is required.", nameof(pages));
        }

        TotalPages = totalPages;
        Pages = Array.AsReadOnly(normalizedPages);
    }

    public int TotalPages { get; }

    public IReadOnlyList<int> Pages { get; }
}

public interface IDocumentTextExtractor
{
    bool Supports(string path);

    ValueTask<DocumentExtractionResult> ExtractAsync(
        Stream source,
        string displayPath,
        long sourceLength,
        CancellationToken cancellationToken = default);
}

public sealed class DocumentTextExtractionService : IDocumentTextExtractor
{
    public const long MaxDocumentBytes = 50L * 1024 * 1024;
    public const int MaxExtractedCharacters = 16 * 1024 * 1024;

    private const long MaxXmlPartBytes = 16L * 1024 * 1024;
    private const long MaxArchiveExpandedBytes = 512L * 1024 * 1024;
    private const int MaxArchiveEntries = 10_000;
    private const int MaxSpreadsheetRowsPerSheet = 5_000;
    private const int MaxSpreadsheetColumns = 256;
    private const int MaxSpreadsheetCellsVisitedPerRow = 2_048;
    private const int MaxPdfPages = 10_000;
    private const int PdfEmptyPageCharacters = 20;
    private const int PdfCoverageMinimumEmptyPages = 2;
    private const double PdfCoverageMinimumEmptyRatio = .20;
    private const int PdfCoverageAbsoluteEmptyPages = 10;
    private const int PdfGapMapMaximumEntries = 20;

    private static readonly HashSet<string> Extensions = new(
        [".ipynb", ".docx", ".xlsx", ".pptx", ".pdf"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly XNamespace WordNamespace =
        "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace SpreadsheetNamespace =
        "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace DrawingNamespace =
        "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace PresentationNamespace =
        "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace OfficeRelationshipNamespace =
        "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PackageRelationshipNamespace =
        "http://schemas.openxmlformats.org/package/2006/relationships";

    public bool Supports(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return Extensions.Contains(Path.GetExtension(path));
    }

    public async ValueTask<DocumentExtractionResult> ExtractAsync(
        Stream source,
        string displayPath,
        long sourceLength,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayPath);
        if (sourceLength < 0 || sourceLength > MaxDocumentBytes)
        {
            throw new DocumentExtractionException(
                $"Document is too large to extract ({sourceLength:N0} bytes; limit {MaxDocumentBytes:N0}).");
        }

        var extension = Path.GetExtension(displayPath).ToLowerInvariant();
        if (!Extensions.Contains(extension))
        {
            throw new DocumentExtractionException($"Unsupported document type '{extension}'.");
        }

        source.Position = 0;
        using var copy = new MemoryStream(
            sourceLength > 0 && sourceLength <= int.MaxValue ? (int)sourceLength : 0);
        var buffer = new byte[81920];
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            if (read > MaxDocumentBytes - copy.Length)
            {
                throw new DocumentExtractionException(
                    $"Document is too large to extract (limit {MaxDocumentBytes:N0} bytes).");
            }
            await copy.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        var bytes = copy.ToArray();
        try
        {
            return extension switch
            {
                ".ipynb" => ExtractNotebook(bytes, cancellationToken),
                ".docx" => ExtractDocx(bytes, cancellationToken),
                ".xlsx" => ExtractXlsx(bytes, cancellationToken),
                ".pptx" => ExtractPptx(bytes, cancellationToken),
                ".pdf" => ExtractPdf(bytes, displayPath, cancellationToken),
                _ => throw new DocumentExtractionException($"Unsupported document type '{extension}'."),
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (DocumentExtractionException)
        {
            throw;
        }
        catch (InvalidDataException exception)
        {
            throw new DocumentExtractionException(
                $"Malformed {extension.TrimStart('.').ToUpperInvariant()} document.",
                exception);
        }
        catch (JsonException exception)
        {
            throw new DocumentExtractionException("Notebook JSON is malformed.", exception);
        }
        catch (XmlException exception)
        {
            throw new DocumentExtractionException(
                $"Malformed XML in {extension.TrimStart('.').ToUpperInvariant()} document.",
                exception);
        }
        catch (Exception exception)
        {
            throw new DocumentExtractionException(
                $"{extension.TrimStart('.').ToUpperInvariant()} extraction failed ({exception.GetType().Name}).",
                exception);
        }
    }

    private static DocumentExtractionResult ExtractNotebook(
        byte[] bytes,
        CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
            MaxDepth = 128,
        });
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new DocumentExtractionException("Notebook root is not an object.");
        }

        JsonElement cells;
        if (!document.RootElement.TryGetProperty("cells", out cells)
            || cells.ValueKind != JsonValueKind.Array)
        {
            throw new DocumentExtractionException("Notebook contains no cells array.");
        }

        var counts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["markdown"] = 0,
            ["code"] = 0,
            ["raw"] = 0,
        };
        var output = new BoundedTextBuilder();
        foreach (var cell in cells.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (cell.ValueKind != JsonValueKind.Object
                || !cell.TryGetProperty("cell_type", out var typeNode))
            {
                continue;
            }

            var type = typeNode.GetString();
            if (type is null || !counts.ContainsKey(type))
            {
                continue;
            }

            counts[type]++;
            var label = type switch
            {
                "markdown" => "Markdown",
                "code" => "Code",
                _ => "Raw",
            };
            output.AppendLine($"# -- {label} cell {counts[type]} --");
            if (cell.TryGetProperty("source", out var source))
            {
                AppendNotebookSource(output, source);
            }
            output.AppendLine();
        }

        return Complete(output, "ipynb", "Notebook contains no readable cells.");
    }

    private static void AppendNotebookSource(BoundedTextBuilder output, JsonElement source)
    {
        if (source.ValueKind == JsonValueKind.String)
        {
            output.Append(source.GetString() ?? string.Empty);
            EnsureTrailingLine(output);
            return;
        }
        if (source.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var part in source.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.String)
            {
                output.Append(part.GetString() ?? string.Empty);
            }
        }
        EnsureTrailingLine(output);
    }

    private static DocumentExtractionResult ExtractDocx(
        byte[] bytes,
        CancellationToken cancellationToken)
    {
        using var archive = OpenZip(bytes, "DOCX");
        var document = ReadXml(archive, "word/document.xml");
        var output = new BoundedTextBuilder();
        foreach (var paragraph in document.Descendants(WordNamespace + "p"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = new StringBuilder();
            foreach (var node in paragraph.Descendants())
            {
                if (node.Name == WordNamespace + "t")
                {
                    line.Append(node.Value);
                }
                else if (node.Name == WordNamespace + "tab")
                {
                    line.Append('\t');
                }
                else if (node.Name == WordNamespace + "br"
                         || node.Name == WordNamespace + "cr")
                {
                    line.AppendLine();
                }
            }
            output.AppendLine(line.ToString());
        }

        return Complete(output, "docx", "DOCX contains no extractable text.");
    }

    private static DocumentExtractionResult ExtractXlsx(
        byte[] bytes,
        CancellationToken cancellationToken)
    {
        using var archive = OpenZip(bytes, "XLSX");
        var names = archive.Entries
            .Select(entry => entry.FullName)
            .ToHashSet(StringComparer.Ordinal);
        var sharedStrings = ReadSharedStrings(archive, names);
        var workbook = ReadXml(archive, "xl/workbook.xml");
        var relationships = ReadRelationships(
            archive,
            "xl/_rels/workbook.xml.rels");
        var output = new BoundedTextBuilder();
        var visibleSheets = 0;

        foreach (var sheet in workbook.Descendants(SpreadsheetNamespace + "sheet"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = (string?)sheet.Attribute("state") ?? "visible";
            if (state is "hidden" or "veryHidden")
            {
                continue;
            }

            var relationshipId = (string?)sheet.Attribute(OfficeRelationshipNamespace + "id");
            if (relationshipId is null
                || !relationships.TryGetValue(relationshipId, out var target))
            {
                continue;
            }

            var part = ResolveArchiveTarget("xl/workbook.xml", target);
            if (!names.Contains(part))
            {
                continue;
            }

            visibleSheets++;
            output.AppendLine($"# -- Sheet: {(string?)sheet.Attribute("name") ?? "Sheet"} --");
            var sheetDocument = ReadXml(archive, part);
            var rowCount = 0;
            foreach (var row in sheetDocument.Descendants(SpreadsheetNamespace + "row"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (rowCount++ >= MaxSpreadsheetRowsPerSheet)
                {
                    output.AppendLine("[Rows truncated at the 5,000-row extraction limit]");
                    break;
                }

                var cells = new SortedDictionary<int, string>();
                var inferredColumn = 0;
                var visitedCells = 0;
                foreach (var cell in row.Elements(SpreadsheetNamespace + "c"))
                {
                    if (visitedCells++ >= MaxSpreadsheetCellsVisitedPerRow)
                    {
                        break;
                    }
                    var reference = (string?)cell.Attribute("r");
                    var column = reference is null
                        ? inferredColumn
                        : SpreadsheetColumnIndex(reference);
                    inferredColumn = column + 1;
                    if (column < 0 || column >= MaxSpreadsheetColumns)
                    {
                        continue;
                    }
                    cells[column] = SpreadsheetCellValue(cell, sharedStrings);
                }

                var last = cells.Count == 0 ? -1 : cells.Keys.Max();
                output.AppendLine(last < 0
                    ? string.Empty
                    : string.Join('\t', Enumerable.Range(0, last + 1)
                        .Select(index => cells.GetValueOrDefault(index, string.Empty))));
            }
            output.AppendLine();
        }

        if (visibleSheets == 0)
        {
            throw new DocumentExtractionException("XLSX has no visible readable sheets.");
        }
        return Complete(output, "xlsx", "XLSX contains no extractable cells.");
    }

    private static DocumentExtractionResult ExtractPptx(
        byte[] bytes,
        CancellationToken cancellationToken)
    {
        using var archive = OpenZip(bytes, "PPTX");
        var presentation = ReadXml(archive, "ppt/presentation.xml");
        var relationships = ReadRelationships(
            archive,
            "ppt/_rels/presentation.xml.rels");
        var output = new BoundedTextBuilder();
        var slideNumber = 0;

        foreach (var slideId in presentation.Descendants(PresentationNamespace + "sldId"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relationshipId = (string?)slideId.Attribute(OfficeRelationshipNamespace + "id");
            if (relationshipId is null
                || !relationships.TryGetValue(relationshipId, out var target))
            {
                continue;
            }

            var part = ResolveArchiveTarget("ppt/presentation.xml", target);
            var slide = ReadXml(archive, part);
            slideNumber++;
            output.AppendLine($"# -- Slide {slideNumber} --");
            foreach (var paragraph in slide.Descendants(DrawingNamespace + "p"))
            {
                var text = string.Concat(
                    paragraph.Descendants(DrawingNamespace + "t")
                        .Select(node => node.Value));
                if (!string.IsNullOrWhiteSpace(text))
                {
                    output.AppendLine(text);
                }
            }
            output.AppendLine();
        }

        return Complete(output, "pptx", "PPTX contains no readable slides.");
    }

    private static DocumentExtractionResult ExtractPdf(
        byte[] bytes,
        string displayPath,
        CancellationToken cancellationToken)
    {
        using var document = PdfDocument.Open(bytes);
        if (document.NumberOfPages > MaxPdfPages)
        {
            throw new DocumentExtractionException(
                $"PDF has {document.NumberOfPages:N0} pages; the extraction limit is {MaxPdfPages:N0}.");
        }
        var pageTexts = new List<string>(document.NumberOfPages);
        foreach (var page in document.GetPages())
        {
            cancellationToken.ThrowIfCancellationRequested();
            pageTexts.Add(ContentOrderTextExtractor.GetText(page) ?? string.Empty);
        }

        if (pageTexts.Count == 0)
        {
            throw new DocumentExtractionException("PDF contains no pages.");
        }

        var emptyPages = pageTexts
            .Select((text, index) => (Text: text, Page: index + 1))
            .Where(item => item.Text.Trim().Length < PdfEmptyPageCharacters)
            .Select(item => item.Page)
            .ToArray();
        if (pageTexts.All(string.IsNullOrWhiteSpace))
        {
            throw new DocumentNeedsOcrException(pageTexts.Count, emptyPages);
        }

        var hasCoverageWarning = emptyPages.Length >= PdfCoverageMinimumEmptyPages
                                 && (emptyPages.Length >= PdfCoverageAbsoluteEmptyPages
                                     || (double)emptyPages.Length / pageTexts.Count
                                     >= PdfCoverageMinimumEmptyRatio);
        var output = new BoundedTextBuilder();
        if (hasCoverageWarning)
        {
            output.AppendLine(BuildPdfCoverageWarning(
                displayPath,
                pageTexts,
                emptyPages));
        }
        for (var index = 0; index < pageTexts.Count; index++)
        {
            output.AppendLine($"# -- PDF page {index + 1} --");
            var text = pageTexts[index].TrimEnd();
            output.AppendLine(string.IsNullOrWhiteSpace(text)
                ? "[No extractable text on this page; it may be blank or scanned.]"
                : text);
            output.AppendLine();
        }

        var result = Complete(output, "pdf", "PDF contains no extractable text.");
        return result with
        {
            HasCoverageWarning = hasCoverageWarning,
            TextlessPages = hasCoverageWarning ? emptyPages : null,
        };
    }

    private static string BuildPdfCoverageWarning(
        string displayPath,
        IReadOnlyList<string> pageTexts,
        IReadOnlyList<int> emptyPages)
    {
        var ranges = GroupRanges(emptyPages);
        var lines = new List<string>
        {
            $"[EXTRACTION COVERAGE WARNING: {emptyPages.Count} of {pageTexts.Count} pages in '{Path.GetFileName(displayPath)}' yielded no text.",
            "Those pages may be scanned images or blank; their content is missing from the extraction below.",
            "Unreadable gaps, labeled with the nearest preceding readable page:",
        };
        foreach (var (start, end) in ranges.Take(PdfGapMapMaximumEntries))
        {
            var context = string.Empty;
            for (var preceding = start - 2; preceding >= 0; preceding--)
            {
                var compact = CollapseWhitespace(pageTexts[preceding]);
                if (compact.Length >= PdfEmptyPageCharacters)
                {
                    context = $" after \"{compact[..Math.Min(60, compact.Length)]}\" (page {preceding + 1})";
                    break;
                }
            }
            lines.Add(start == end
                ? $"  page {start}{context}"
                : $"  pages {start}-{end}{context}");
        }
        if (ranges.Count > PdfGapMapMaximumEntries)
        {
            var remaining = ranges.Skip(PdfGapMapMaximumEntries).Sum(range => range.End - range.Start + 1);
            lines.Add($"  ... {ranges.Count - PdfGapMapMaximumEntries} more gaps ({remaining} pages)");
        }
        lines.Add(
            "Check skills_list for a document/OCR workflow. Otherwise render only the page ranges "
            + "that matter with an installed local PDF renderer, then inspect the images with "
            + "vision_analyze.]\n");
        return string.Join('\n', lines);
    }

    private static List<(int Start, int End)> GroupRanges(IReadOnlyList<int> pages)
    {
        var result = new List<(int Start, int End)>();
        foreach (var page in pages)
        {
            if (result.Count > 0 && page == result[^1].End + 1)
            {
                result[^1] = (result[^1].Start, page);
            }
            else
            {
                result.Add((page, page));
            }
        }
        return result;
    }

    private static string CollapseWhitespace(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static ZipArchive OpenZip(byte[] bytes, string format)
    {
        try
        {
            var archive = new ZipArchive(
                new MemoryStream(bytes, writable: false),
                ZipArchiveMode.Read);
            if (archive.Entries.Count > MaxArchiveEntries)
            {
                var entryCount = archive.Entries.Count;
                archive.Dispose();
                throw new DocumentExtractionException(
                    $"{format} archive has too many entries ({entryCount:N0}; limit {MaxArchiveEntries:N0}).");
            }

            long expandedBytes = 0;
            foreach (var entry in archive.Entries)
            {
                if (entry.Length > MaxArchiveExpandedBytes - expandedBytes)
                {
                    archive.Dispose();
                    throw new DocumentExtractionException(
                        $"{format} archive expands beyond the {MaxArchiveExpandedBytes:N0}-byte safety limit.");
                }
                expandedBytes += entry.Length;
            }
            return archive;
        }
        catch (InvalidDataException exception)
        {
            throw new DocumentExtractionException($"Not a valid {format} archive.", exception);
        }
    }

    private static XDocument ReadXml(ZipArchive archive, string name)
    {
        var entry = archive.GetEntry(name)
                    ?? throw new DocumentExtractionException($"Document is missing required part '{name}'.");
        if (entry.Length > MaxXmlPartBytes)
        {
            throw new DocumentExtractionException(
                $"Document XML part '{name}' exceeds the {MaxXmlPartBytes:N0}-byte limit.");
        }

        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxXmlPartBytes,
            IgnoreComments = true,
        });
        return XDocument.Load(reader, LoadOptions.None);
    }

    private static Dictionary<string, string> ReadRelationships(
        ZipArchive archive,
        string path)
    {
        var document = ReadXml(archive, path);
        return document
            .Descendants(PackageRelationshipNamespace + "Relationship")
            .Where(node => node.Attribute("Id") is not null
                           && node.Attribute("Target") is not null
                           && !string.Equals(
                               (string?)node.Attribute("TargetMode"),
                               "External",
                               StringComparison.OrdinalIgnoreCase))
            .ToDictionary(
                node => (string)node.Attribute("Id")!,
                node => (string)node.Attribute("Target")!,
                StringComparer.Ordinal);
    }

    private static List<string> ReadSharedStrings(
        ZipArchive archive,
        IReadOnlySet<string> names)
    {
        if (!names.Contains("xl/sharedStrings.xml"))
        {
            return [];
        }
        var document = ReadXml(archive, "xl/sharedStrings.xml");
        return document.Descendants(SpreadsheetNamespace + "si")
            .Select(item => string.Concat(
                item.Descendants(SpreadsheetNamespace + "t")
                    .Select(node => node.Value)))
            .ToList();
    }

    private static string SpreadsheetCellValue(
        XElement cell,
        IReadOnlyList<string> sharedStrings)
    {
        var type = (string?)cell.Attribute("t") ?? string.Empty;
        if (type == "inlineStr")
        {
            return string.Concat(
                cell.Descendants(SpreadsheetNamespace + "t")
                    .Select(node => node.Value));
        }

        var value = cell.Element(SpreadsheetNamespace + "v")?.Value ?? string.Empty;
        if (type == "s"
            && int.TryParse(value, out var index)
            && index >= 0
            && index < sharedStrings.Count)
        {
            return sharedStrings[index];
        }
        if (type == "b")
        {
            return value is "1" or "true" or "TRUE" ? "TRUE" : "FALSE";
        }
        return value;
    }

    private static int SpreadsheetColumnIndex(string reference)
    {
        var index = 0;
        var found = false;
        foreach (var character in reference)
        {
            if (!char.IsAsciiLetter(character))
            {
                break;
            }
            found = true;
            index = checked(index * 26 + char.ToUpperInvariant(character) - 'A' + 1);
            if (index > MaxSpreadsheetColumns)
            {
                return index - 1;
            }
        }
        return found ? index - 1 : -1;
    }

    private static string ResolveArchiveTarget(string sourcePart, string target)
    {
        var normalizedTarget = target.Replace('\\', '/');
        var baseParts = normalizedTarget.StartsWith('/')
            ? new List<string>()
            : sourcePart.Split('/').SkipLast(1).ToList();
        foreach (var part in normalizedTarget.TrimStart('/').Split('/'))
        {
            if (part is "" or ".")
            {
                continue;
            }
            if (part == "..")
            {
                if (baseParts.Count == 0)
                {
                    throw new DocumentExtractionException("Document relationship escapes the archive root.");
                }
                baseParts.RemoveAt(baseParts.Count - 1);
                continue;
            }
            baseParts.Add(part);
        }
        return string.Join('/', baseParts);
    }

    private static DocumentExtractionResult Complete(
        BoundedTextBuilder output,
        string format,
        string emptyError)
    {
        var text = output.ToString().TrimEnd();
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new DocumentExtractionException(emptyError);
        }
        return new DocumentExtractionResult(text + "\n", format);
    }

    private static void EnsureTrailingLine(BoundedTextBuilder output)
    {
        if (!output.EndsWithNewLine)
        {
            output.AppendLine();
        }
    }

    private sealed class BoundedTextBuilder
    {
        private readonly StringBuilder _builder = new();

        public bool EndsWithNewLine => _builder.Length > 0 && _builder[^1] == '\n';

        public void Append(string value)
        {
            EnsureCapacity(value.Length);
            _builder.Append(value);
        }

        public void AppendLine(string value = "")
        {
            EnsureCapacity(value.Length + 1);
            _builder.Append(value).Append('\n');
        }

        public override string ToString() => _builder.ToString();

        private void EnsureCapacity(int additionalCharacters)
        {
            if (additionalCharacters < 0
                || _builder.Length > MaxExtractedCharacters - additionalCharacters)
            {
                throw new DocumentExtractionException(
                    $"Extracted document text exceeds the {MaxExtractedCharacters:N0}-character safety limit.");
            }
        }
    }
}
