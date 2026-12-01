using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Xml;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using SecurityPolicy.Application.Documents;
using SecurityPolicy.Application.Processing;
using SecurityPolicy.Domain.Processing;

namespace SecurityPolicy.Infrastructure.Processing;

/// <summary>
/// DOCX extraction with the Open XML SDK (MIT), read-only. The package is pre-checked (entry count, total
/// uncompressed size, compression ratio, entry names) before it is opened, the SDK's XML readers prohibit DTDs
/// (no external entity resolution) and limit characters per part, and only the main document, styles, numbering,
/// footnotes and endnotes parts are read: macros, embedded objects, external relationships and headers/footers are
/// never executed, fetched or followed. Body content is walked in document order. DOCX has no fixed pages, so
/// blocks carry structural references (paragraph, table and row indexes) and never page numbers.
/// <list type="bullet">
/// <item>The first paragraph in the "Title" style is the document title; section headings are levelled below it.</item>
/// <item>Automatic numbering labels ("1.", "2.1", "a)") are reconstructed from the numbering part where the format
/// is supported (see <see cref="WordNumbering"/>); typed numbers are preserved as they are.</item>
/// <item>Table rows marked "repeat as header row" (or a header-like first row) are flagged as column headers.</item>
/// <item>Footnotes and endnotes are placed right after the paragraph that references them ("Footnote 1: …"), and the
/// reference itself is kept as "[1]".</item>
/// </list>
/// </summary>
internal sealed class DocxTextExtractor : IDocumentTextExtractor
{
    public const string EngineName = "DocumentFormat.OpenXml";
    private const int MaxCompressionRatio = 200;
    private const int MaximumHeaderCellLength = 60;

    private static readonly string EngineVersion =
        typeof(WordprocessingDocument).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? typeof(WordprocessingDocument).Assembly.GetName().Version?.ToString() ?? "unknown";

    private sealed record StyleInfo(string? Name, int? OutlineLevel, int? NumberingId, int? NumberingLevel, string? BasedOn);

    private sealed class State(ExtractionLimits limits, CancellationToken cancellationToken, WordNumbering numbering,
        IReadOnlyDictionary<long, string> footnotes, IReadOnlyDictionary<long, string> endnotes)
    {
        public List<RawBlock> Blocks { get; } = [];
        public WordNumbering Numbering { get; } = numbering;
        public int Paragraphs { get; set; }
        public int Tables { get; set; }
        public long Characters { get; set; }
        public int EmbeddedObjects { get; set; }
        public int NestedTables { get; set; }
        public bool NumberingReferenced { get; set; }
        public bool SkippedParts { get; set; }
        public bool TitleFound { get; set; }
        public int Notes { get; private set; }

        /// <summary>Notes referenced by the paragraph or row being read, emitted after it.</summary>
        public List<string> PendingNotes { get; } = [];

        /// <summary>Registers a footnote/endnote reference and returns the marker kept in the text.</summary>
        public string Reference(bool endnote, long id)
        {
            string? text = (endnote ? endnotes : footnotes).GetValueOrDefault(id);
            if (string.IsNullOrWhiteSpace(text))
            {
                return string.Empty;
            }

            Notes++;
            string number = Notes.ToString(CultureInfo.InvariantCulture);
            PendingNotes.Add($"{(endnote ? "Endnote" : "Footnote")} {number}: {text}");
            return $"[{number}]";
        }

        public void FlushNotes()
        {
            foreach (string note in PendingNotes)
            {
                Add(new RawBlock(ContentBlockType.Paragraph, note));
            }

            PendingNotes.Clear();
        }

        public void Add(RawBlock block)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Characters += block.Text.Length;
            if (Characters > limits.MaximumCharacters)
            {
                throw new DocumentExtractionException(ProcessingFailureCode.ProcessingLimitExceeded,
                    $"The extracted text exceeds the configured limit of {limits.MaximumCharacters:N0} characters. Nothing was published.");
            }

            if (Blocks.Count >= limits.MaximumBlocks)
            {
                throw new DocumentExtractionException(ProcessingFailureCode.ProcessingLimitExceeded,
                    $"The document contains more than the configured limit of {limits.MaximumBlocks:N0} content blocks. Nothing was published.");
            }

            Blocks.Add(block);
        }
    }

    public bool CanExtract(string contentType) => contentType == SupportedFileTypes.DocxContentType;

    public RawExtraction Extract(ReadOnlyMemory<byte> content, ExtractionLimits limits, CancellationToken cancellationToken)
    {
        byte[] bytes = content.ToArray();
        CheckPackage(bytes, limits);
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using WordprocessingDocument document = WordprocessingDocument.Open(stream, false, new OpenSettings
            {
                AutoSave = false,
                MaxCharactersInPart = Math.Min(limits.MaximumDecompressedBytes, int.MaxValue)
            });
            return ExtractDocument(document, limits, cancellationToken);
        }
        catch (Exception exception) when (exception is OpenXmlPackageException or InvalidDataException or XmlException or
            FileFormatException or InvalidOperationException or IOException or NotSupportedException or ArgumentException &&
            exception is not (DocumentExtractionException or OperationCanceledException))
        {
            throw new DocumentExtractionException(ProcessingFailureCode.InvalidDocument,
                "The Word document is damaged, uses an unsupported structure or contains prohibited markup (for example a DTD).", exception);
        }
    }

    /// <summary>Archive-bomb and path-safety checks on the raw ZIP before any XML is parsed.</summary>
    private static void CheckPackage(byte[] bytes, ExtractionLimits limits)
    {
        try
        {
            using var archive = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
            if (archive.Entries.Count > limits.MaximumArchiveEntries)
            {
                throw new DocumentExtractionException(ProcessingFailureCode.ProcessingLimitExceeded,
                    $"The Word package has {archive.Entries.Count:N0} entries; the configured limit is {limits.MaximumArchiveEntries:N0}.");
            }

            long total = 0;
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string name = entry.FullName;
                if (name.StartsWith('/') || name.Contains('\\') || name.Split('/').Contains(".."))
                {
                    throw new DocumentExtractionException(ProcessingFailureCode.InvalidDocument, "The Word package contains unsafe entry names.");
                }

                total += entry.Length;
                if (total > limits.MaximumDecompressedBytes)
                {
                    throw new DocumentExtractionException(ProcessingFailureCode.ProcessingLimitExceeded,
                        $"The Word package expands beyond the configured limit of {limits.MaximumDecompressedBytes / (1024 * 1024):N0} MiB.");
                }

                if (entry.Length > 1024 * 1024 && entry.CompressedLength > 0 && entry.Length / entry.CompressedLength > MaxCompressionRatio)
                {
                    throw new DocumentExtractionException(ProcessingFailureCode.ProcessingLimitExceeded,
                        "The Word package has an unsafe compression ratio (possible archive bomb).");
                }
            }
        }
        catch (InvalidDataException exception)
        {
            throw new DocumentExtractionException(ProcessingFailureCode.InvalidDocument, "The Word document package is damaged.", exception);
        }
    }

    private static RawExtraction ExtractDocument(WordprocessingDocument document, ExtractionLimits limits, CancellationToken cancellationToken)
    {
        MainDocumentPart main = document.MainDocumentPart
            ?? throw new DocumentExtractionException(ProcessingFailureCode.InvalidDocument, "The Word document has no main document body.");
        Body body = main.Document?.Body
            ?? throw new DocumentExtractionException(ProcessingFailureCode.InvalidDocument, "The Word document has no main document body.");
        Dictionary<string, StyleInfo> styles = ReadStyles(main.StyleDefinitionsPart?.Styles);
        var numbering = new WordNumbering(main.NumberingDefinitionsPart?.Numbering);
        var state = new State(limits, cancellationToken, numbering,
            ReadNotes(main.FootnotesPart?.Footnotes?.Elements<Footnote>().Select(n => (n.Id?.Value, n.Type?.Value, (OpenXmlElement)n))),
            ReadNotes(main.EndnotesPart?.Endnotes?.Elements<Endnote>().Select(n => (n.Id?.Value, n.Type?.Value, (OpenXmlElement)n))));
        Walk(body.ChildElements, styles, state);
        List<RawBlock> blocks = LevelBelowTitle(state.Blocks);

        var warnings = new List<string>();
        if (numbering.Labels > 0)
        {
            warnings.Add(string.Create(CultureInfo.InvariantCulture,
                $"{numbering.Labels} automatic numbering label(s) generated by Word (for example \"2.1\" or \"a)\") were reconstructed from the numbering definitions; bullet symbols are not included as text."));
        }

        if (state.NumberingReferenced && (!numbering.HasDefinitions || numbering.UnsupportedFormat))
        {
            warnings.Add(numbering.HasDefinitions
                ? "Automatic list or heading numbers in an unsupported format were not reconstructed; typed numbers are preserved."
                : "Automatic list or heading numbers could not be reconstructed (the document has no numbering definitions); typed numbers are preserved.");
        }

        if (state.Notes > 0)
        {
            warnings.Add(string.Create(CultureInfo.InvariantCulture,
                $"{state.Notes} footnote(s)/endnote(s) were included after the paragraphs that reference them."));
        }

        if (state.EmbeddedObjects > 0)
        {
            warnings.Add($"{state.EmbeddedObjects} embedded object(s) or image(s) were not processed.");
        }

        if (state.NestedTables > 0)
        {
            warnings.Add($"{state.NestedTables} nested table(s) were flattened into their parent cell text.");
        }

        if (state.SkippedParts)
        {
            warnings.Add("Embedded alternative content (altChunk) was not processed.");
        }

        if (main.HeaderParts.Any() || main.FooterParts.Any())
        {
            warnings.Add("Page headers and footers are not included in the extracted text.");
        }

        return new RawExtraction(EngineName, EngineVersion, null, blocks, warnings, [], false);
    }

    /// <summary>When the document has a title, every other heading moves one level down so the title is the root.</summary>
    private static List<RawBlock> LevelBelowTitle(List<RawBlock> blocks)
    {
        if (!blocks.Any(b => b.IsDocumentTitle))
        {
            return blocks;
        }

        return blocks.Select(b => b.Type == ContentBlockType.Heading && !b.IsDocumentTitle
            ? b with { HeadingLevel = Math.Min(9, (b.HeadingLevel ?? 1) + 1) }
            : b).ToList();
    }

    private static Dictionary<long, string> ReadNotes(IEnumerable<(long? Id, FootnoteEndnoteValues? Type, OpenXmlElement Note)>? notes)
    {
        var map = new Dictionary<long, string>();
        if (notes is null)
        {
            return map;
        }

        foreach (var (id, type, note) in notes)
        {
            if (id is not { } key || (type is { } t && t != FootnoteEndnoteValues.Normal) || map.ContainsKey(key))
            {
                continue; // separators and continuation notices are layout, not content
            }

            string text = string.Join(' ', note.Elements<Paragraph>().Select(p => ParagraphText(p, null)).Where(t => !string.IsNullOrWhiteSpace(t)));
            if (!string.IsNullOrWhiteSpace(text))
            {
                map[key] = text.Trim();
            }
        }

        return map;
    }

    private static void Walk(IEnumerable<OpenXmlElement> elements, Dictionary<string, StyleInfo> styles, State state)
    {
        foreach (OpenXmlElement element in elements)
        {
            switch (element)
            {
                case Paragraph paragraph:
                    AddParagraph(paragraph, styles, state);
                    break;
                case Table table:
                    AddTable(table, state);
                    break;
                case SdtBlock sdt when sdt.SdtContentBlock is { } contentBlock:
                    Walk(contentBlock.ChildElements, styles, state);
                    break;
                case AltChunk:
                    state.SkippedParts = true;
                    break;
                case CustomXmlBlock custom:
                    Walk(custom.ChildElements, styles, state);
                    break;
            }
        }
    }

    private static void AddParagraph(Paragraph paragraph, Dictionary<string, StyleInfo> styles, State state)
    {
        state.EmbeddedObjects += paragraph.Descendants<EmbeddedObject>().Count() + paragraph.Descendants<Drawing>().Count();
        string text = ParagraphText(paragraph, state);
        if (string.IsNullOrWhiteSpace(text))
        {
            state.PendingNotes.Clear();
            return;
        }

        state.Paragraphs++;
        ParagraphProperties? properties = paragraph.ParagraphProperties;
        string? styleId = properties?.ParagraphStyleId?.Val?.Value;
        bool title = !state.TitleFound && IsTitleStyle(styleId, styles);
        int? headingLevel = title ? 1 : HeadingLevel(properties, styleId, styles);
        (int NumberingId, int Level)? numbered = Numbering(properties, styleId, styles);
        string? label = null;
        if (numbered is { } n)
        {
            state.NumberingReferenced = true;
            label = state.Numbering.Next(n.NumberingId, n.Level);
        }

        if (label is not null && !text.TrimStart().StartsWith(label, StringComparison.Ordinal))
        {
            text = label + " " + text.TrimStart();
        }

        state.TitleFound |= title;
        ContentBlockType type = headingLevel is not null ? ContentBlockType.Heading
            : numbered is not null ? ContentBlockType.ListItem
            : ContentBlockType.Paragraph;
        state.Add(new RawBlock(type, text, HeadingLevel: headingLevel, ParagraphIndex: state.Paragraphs, IsDocumentTitle: title));
        state.FlushNotes();
    }

    private static void AddTable(Table table, State state)
    {
        int tableIndex = ++state.Tables;
        List<TableRow> rows = table.Elements<TableRow>().ToList();
        bool flaggedHeaders = rows.Any(IsRepeatedHeaderRow);
        int rowIndex = 0;
        foreach (TableRow row in rows)
        {
            rowIndex++;
            var cells = new List<string>();
            foreach (TableCell cell in row.Elements<TableCell>())
            {
                state.NestedTables += cell.Elements<Table>().Count();
                state.EmbeddedObjects += cell.Descendants<EmbeddedObject>().Count() + cell.Descendants<Drawing>().Count();
                // Paragraphs inside text boxes are already included by their containing paragraph.
                cells.Add(string.Join(' ', cell.Descendants<Paragraph>().Where(p => !p.Ancestors<Paragraph>().Any())
                    .Select(p => ParagraphText(p, state)).Where(t => !string.IsNullOrWhiteSpace(t))));
            }

            if (cells.Any(c => !string.IsNullOrWhiteSpace(c)))
            {
                bool header = flaggedHeaders
                    ? IsRepeatedHeaderRow(row)
                    : rowIndex == 1 && rows.Count >= 2 && LooksLikeHeaderRow(cells);
                state.Add(new RawBlock(ContentBlockType.TableRow, string.Join(" | ", cells), TableIndex: tableIndex, RowIndex: rowIndex,
                    IsTableHeader: header));
            }

            state.FlushNotes();
        }
    }

    private static bool IsRepeatedHeaderRow(TableRow row) =>
        row.TableRowProperties?.Elements<TableHeader>().Any(h => h.Val is null || h.Val.Value != OnOffOnlyValues.Off) == true;

    /// <summary>Without Word's header flag, the first row counts as column headers only if it reads like labels.</summary>
    private static bool LooksLikeHeaderRow(List<string> cells) =>
        cells.Count >= 2 && cells.All(c => !string.IsNullOrWhiteSpace(c) && c.Trim().Length <= MaximumHeaderCellLength &&
                                           !c.Any(char.IsDigit) && !c.TrimEnd().EndsWith('.'));

    /// <summary>
    /// Run text in order: text, tabs, breaks and non-breaking hyphens. Deleted revisions and field codes are
    /// excluded. Footnote/endnote references become "[n]" and their text is queued on <paramref name="state"/>.
    /// </summary>
    private static string ParagraphText(Paragraph paragraph, State? state)
    {
        var builder = new StringBuilder();
        foreach (OpenXmlElement node in paragraph.Descendants())
        {
            if (node.Ancestors<Paragraph>().FirstOrDefault() != paragraph)
            {
                continue; // text of nested paragraphs (text boxes) is read with those paragraphs' own text
            }

            switch (node)
            {
                case Text text:
                    builder.Append(text.Text);
                    break;
                case TabChar or PositionalTab:
                    builder.Append('\t');
                    break;
                case Break or CarriageReturn:
                    builder.Append('\n');
                    break;
                case NoBreakHyphen:
                    builder.Append('-');
                    break;
                case FootnoteReference footnote when state is not null && footnote.Id?.Value is { } id:
                    builder.Append(state.Reference(false, id));
                    break;
                case EndnoteReference endnote when state is not null && endnote.Id?.Value is { } id:
                    builder.Append(state.Reference(true, id));
                    break;
            }
        }

        // Text boxes inside the paragraph are appended after the paragraph's own text.
        foreach (Paragraph nested in paragraph.Descendants<Paragraph>())
        {
            string inner = ParagraphText(nested, state);
            if (!string.IsNullOrWhiteSpace(inner))
            {
                builder.Append('\n').Append(inner);
            }
        }

        return builder.ToString();
    }

    private static bool IsTitleStyle(string? styleId, Dictionary<string, StyleInfo> styles)
    {
        if (styleId is null)
        {
            return false;
        }

        string name = styles.TryGetValue(styleId, out StyleInfo? style) ? (style.Name ?? styleId) : styleId;
        return name.Trim().Equals("Title", StringComparison.OrdinalIgnoreCase);
    }

    private static int? HeadingLevel(ParagraphProperties? properties, string? styleId, Dictionary<string, StyleInfo> styles)
    {
        if (properties?.OutlineLevel?.Val?.Value is int direct && direct is >= 0 and < 9)
        {
            return direct + 1;
        }

        string? current = styleId;
        for (int depth = 0; current is not null && depth < 10 && styles.TryGetValue(current, out StyleInfo? style); depth++)
        {
            if (style.OutlineLevel is int outline && outline is >= 0 and < 9)
            {
                return outline + 1;
            }

            string name = (style.Name ?? current).Trim();
            if (name.Equals("Title", StringComparison.OrdinalIgnoreCase))
            {
                return 1;
            }

            if (name.StartsWith("heading", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(name.AsSpan(7).Trim(), out int level) && level is >= 1 and <= 9)
            {
                return level;
            }

            current = style.BasedOn;
        }

        // Without a styles part, Word's built-in heading style identifiers are still recognisable.
        if (styleId is not null && styleId.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(styleId.AsSpan(7), out int fallback) && fallback is >= 1 and <= 9)
        {
            return fallback;
        }

        return null;
    }

    /// <summary>The paragraph's numbering (its own numPr, otherwise its style chain's); numId 0 switches numbering off.</summary>
    private static (int NumberingId, int Level)? Numbering(ParagraphProperties? properties, string? styleId, Dictionary<string, StyleInfo> styles)
    {
        NumberingProperties? own = properties?.NumberingProperties;
        int? ownLevel = own?.NumberingLevelReference?.Val?.Value;
        if (own?.NumberingId?.Val?.Value is int ownId)
        {
            return ownId == 0 ? null : (ownId, ownLevel ?? 0);
        }

        string? current = styleId;
        for (int depth = 0; current is not null && depth < 10 && styles.TryGetValue(current, out StyleInfo? style); depth++)
        {
            if (style.NumberingId is int id)
            {
                return id == 0 ? null : (id, ownLevel ?? style.NumberingLevel ?? 0);
            }

            current = style.BasedOn;
        }

        return own is not null ? (-1, ownLevel ?? 0) : null; // numbered, but the definition is not resolvable
    }

    private static Dictionary<string, StyleInfo> ReadStyles(Styles? styles)
    {
        var map = new Dictionary<string, StyleInfo>(StringComparer.Ordinal);
        if (styles is null)
        {
            return map;
        }

        foreach (Style style in styles.Elements<Style>())
        {
            string? id = style.StyleId?.Value;
            if (id is null || map.ContainsKey(id))
            {
                continue;
            }

            StyleParagraphProperties? properties = style.StyleParagraphProperties;
            NumberingProperties? numbering = properties?.NumberingProperties;
            map[id] = new StyleInfo(style.StyleName?.Val?.Value, properties?.OutlineLevel?.Val?.Value,
                numbering?.NumberingId?.Val?.Value, numbering?.NumberingLevelReference?.Val?.Value, style.BasedOn?.Val?.Value);
        }

        return map;
    }
}
