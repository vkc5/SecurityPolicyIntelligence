using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using SecurityPolicy.Application.Documents;
using SecurityPolicy.Application.Processing;
using SecurityPolicy.Domain.Processing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.DocumentLayoutAnalysis;
using UglyToad.PdfPig.DocumentLayoutAnalysis.PageSegmenter;
using UglyToad.PdfPig.DocumentLayoutAnalysis.ReadingOrderDetector;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;
using UglyToad.PdfPig.Exceptions;

namespace SecurityPolicy.Infrastructure.Processing;

/// <summary>
/// PDF text extraction with PdfPig (Apache-2.0). Words are grouped into blocks with the Docstrum page segmenter and
/// ordered with PdfPig's unsupervised reading-order detector, which handles ordinary single- and multi-column
/// layouts but is not guaranteed for complex layouts. Every block keeps its 1-based page number.
/// <para>
/// Structure is inferred conservatively (see docs/architecture/document-processing-pipeline.md): right-to-left
/// lines are restored from the visual glyph order PDF generators write to logical order; page numbers and running
/// headers/footers repeated in the page margins are removed (the first occurrence of a repeated line is kept); the
/// document title is recognised from the first page's title typography; and heading levels use one scale (title 1,
/// then section numbering depth or typography). Encrypted PDFs are refused (no password bypass), pages with images
/// but no text are reported as requiring OCR, and no OCR is performed.
/// </para>
/// </summary>
internal sealed partial class PdfTextExtractor : IDocumentTextExtractor
{
    public const string EngineName = "PdfPig";

    /// <summary>Fraction of the page height at the top and bottom treated as the margin for running headers/footers.</summary>
    private const double MarginBand = 0.075;

    private static readonly string EngineVersion =
        typeof(PdfDocument).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? typeof(PdfDocument).Assembly.GetName().Version?.ToString() ?? "unknown";

    /// <summary>Fraction of the page width at the left and right treated as the margin (vertical running text).</summary>
    private const double SideMarginBand = 0.10;

    // Pipeline 2.3: pages that are images of text. A page with images whose body text (after running headers, footers
    // and page numbers are removed) is shorter than this is flagged as requiring OCR when the images cover a substantial
    // part of the page or the text is drawn as many image fragments. Measured on the real-world dataset: image-based NCA
    // publications have 84–86 % of pages flagged; text publications at most a cover or full-page figure.
    private const int ImagePageMaximumBodyCharacters = 200;
    private const double ImagePageMinimumCoverage = 0.25;
    private const int ImagePageMinimumImages = 20;

    /// <param name="FirstTop">Top of the first line (with <paramref name="FirstBottom"/>: the first line's vertical extent).</param>
    /// <param name="IsList">The block was a bullet glyph merged with its item text.</param>
    private sealed record Candidate(int Page, string Text, double FontSize, bool Bold, int Lines, double Top, double Bottom,
        double PageHeight, double Left, double Right, double PageWidth, double FirstTop, double FirstBottom, bool IsList = false,
        TableCell? Table = null)
    {
        public bool IsTableRow => Table is not null;

        public bool InMargin => Top >= PageHeight * (1 - MarginBand) || Bottom <= PageHeight * MarginBand ||
            Right <= PageWidth * SideMarginBand || Left >= PageWidth * (1 - SideMarginBand);

        /// <summary>Whether the first lines of two blocks sit on the same text line (vertical overlap ≥ half the smaller line).</summary>
        public bool SameLine(Candidate other)
        {
            double overlap = Math.Min(FirstTop, other.FirstTop) - Math.Max(FirstBottom, other.FirstBottom);
            double height = Math.Min(FirstTop - FirstBottom, other.FirstTop - other.FirstBottom);
            return Page == other.Page && height > 0 && overlap >= height * 0.5;
        }
    }

    /// <summary>Position of a reconstructed table row.</summary>
    private sealed record TableCell(int TableIndex, int RowIndex, bool IsHeader);

    /// <summary>One table row: its cells left to right, each the text line(s) of one cell.</summary>
    private sealed record TableRowLines(int Index, List<IReadOnlyList<TextLine>> Cells);

    public bool CanExtract(string contentType) => contentType == SupportedFileTypes.PdfContentType;

    public RawExtraction Extract(ReadOnlyMemory<byte> content, ExtractionLimits limits, CancellationToken cancellationToken)
    {
        PdfDocument document;
        try
        {
            document = PdfDocument.Open(content, new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true, ClipPaths = false });
        }
        catch (PdfDocumentEncryptedException exception)
        {
            throw PasswordProtected(exception);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            throw new DocumentExtractionException(ProcessingFailureCode.InvalidDocument, "The PDF file is damaged or uses an unsupported structure.", exception);
        }

        using (document)
        {
            try
            {
                return ExtractDocument(document, limits, cancellationToken);
            }
            catch (PdfDocumentEncryptedException exception)
            {
                throw PasswordProtected(exception);
            }
            catch (Exception exception) when (exception is not (DocumentExtractionException or OperationCanceledException or OutOfMemoryException))
            {
                throw new DocumentExtractionException(ProcessingFailureCode.InvalidDocument, "The PDF content could not be read (damaged or unsupported structure).", exception);
            }
        }
    }

    private static RawExtraction ExtractDocument(PdfDocument document, ExtractionLimits limits, CancellationToken cancellationToken)
    {
        if (document.IsEncrypted)
        {
            // Even when no user password is needed, the owner restrictions are respected: no text is extracted.
            throw PasswordProtected(null);
        }

        int pageCount = document.NumberOfPages;
        if (pageCount > limits.MaximumPages)
        {
            throw new DocumentExtractionException(ProcessingFailureCode.ProcessingLimitExceeded,
                $"The PDF has {pageCount:N0} pages; the configured limit is {limits.MaximumPages:N0}.");
        }

        var candidates = new List<Candidate>();
        var pagesWithoutText = new List<int>();
        var pageImages = new Dictionary<int, (int Count, double Coverage)>();
        var sizeHistogram = new Dictionary<int, long>(); // font size in tenths of a point → character count
        long characters = 0;
        int pagesWithText = 0;
        bool rightToLeft = false;
        int tableCount = 0;
        (int Index, int Columns, int Page, int Rows, int CandidateCount)? lastTable = null;
        for (int number = 1; number <= pageCount; number++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Page page = document.GetPage(number);
            IReadOnlyList<Letter> letters = page.Letters;
            if (!letters.Any(l => !string.IsNullOrWhiteSpace(l.Value)))
            {
                if (page.NumberOfImages > 0)
                {
                    pagesWithoutText.Add(number);
                }

                continue;
            }

            pagesWithText++;
            if (page.NumberOfImages > 0)
            {
                pageImages[number] = ImageCoverage(page);
            }

            IEnumerable<Word> words = NearestNeighbourWordExtractor.Instance.GetWords(letters).Select(InVisualOrder);
            IReadOnlyList<TextBlock> blocks = DocstrumBoundingBoxes.Instance.GetBlocks(words);
            IEnumerable<TextBlock> ordered = UnsupervisedReadingOrderDetector.Instance.Get(blocks).OrderBy(b => b.ReadingOrder);
            List<IReadOnlyList<TextLine>> groups = AttachLineMarkers([.. ordered.SelectMany(block => SplitByTypography(block.TextLines))], out Dictionary<TextLine, string> prefixes);
            Dictionary<int, List<TableRowLines>> tables = DetectTables(groups, out HashSet<int> consumed);
            for (int g = 0; g < groups.Count; g++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (tables.TryGetValue(g, out List<TableRowLines>? rows))
                {
                    // Table continued from the previous page: same column count and the table was the last content.
                    bool continues = lastTable is { } last && last.Page == number - 1 && last.Columns == rows[0].Cells.Count &&
                                     candidates.Skip(last.CandidateCount).All(c => c.InMargin);
                    int tableIndex = continues ? lastTable!.Value.Index : ++tableCount;
                    int rowIndex = continues ? lastTable!.Value.Rows : 0;
                    foreach (TableRowLines row in rows)
                    {
                        string rowText = string.Join(" | ", row.Cells.Select(cell => LinesText(cell, ref rightToLeft, prefixes)));
                        rowIndex++;
                        bool header = row.Index == 0 && row.Cells.All(cell => Letters(cell) is { Count: > 0 } l && l.All(IsBold));
                        Add(row.Cells.SelectMany(c => c).ToList(), rowText, new TableCell(tableIndex, rowIndex, header));
                    }

                    lastTable = (tableIndex, rows[0].Cells.Count, number, rowIndex, candidates.Count);
                    continue;
                }

                if (!consumed.Contains(g))
                {
                    Add(groups[g], LinesText(groups[g], ref rightToLeft, prefixes), null);
                }
            }

            void Add(IReadOnlyList<TextLine> lines, string text, TableCell? cell)
            {
                if (string.IsNullOrWhiteSpace(text))
                {
                    return;
                }

                characters += text.Length;
                if (characters > limits.MaximumCharacters)
                {
                    throw new DocumentExtractionException(ProcessingFailureCode.ProcessingLimitExceeded,
                        $"The extracted text exceeds the configured limit of {limits.MaximumCharacters:N0} characters. Nothing was published.");
                }

                if (candidates.Count >= limits.MaximumBlocks)
                {
                    throw new DocumentExtractionException(ProcessingFailureCode.ProcessingLimitExceeded,
                        $"The PDF contains more than the configured limit of {limits.MaximumBlocks:N0} text blocks. Nothing was published.");
                }

                List<Letter> blockLetters = Letters(lines);
                double size = blockLetters.Count == 0 ? 0 : blockLetters.Average(l => l.PointSize);
                bool bold = blockLetters.Count > 0 && blockLetters.All(IsBold);
                foreach (Letter letter in blockLetters)
                {
                    int key = (int)Math.Round(letter.PointSize * 10);
                    sizeHistogram[key] = sizeHistogram.GetValueOrDefault(key) + 1;
                }

                TextLine first = lines.OrderByDescending(l => l.BoundingBox.Top).First();
                candidates.Add(new Candidate(number, text, size, bold, cell is null ? lines.Count : 1,
                    lines.Max(l => l.BoundingBox.Top), lines.Min(l => l.BoundingBox.Bottom), page.Height,
                    lines.Min(l => l.BoundingBox.Left), lines.Max(l => l.BoundingBox.Right), page.Width,
                    cell is null ? lines[0].BoundingBox.Top : first.BoundingBox.Top,
                    cell is null ? lines[0].BoundingBox.Bottom : first.BoundingBox.Bottom,
                    IsList: cell is null && prefixes.TryGetValue(lines[0], out string? prefix) && BulletGlyph().IsMatch(prefix), Table: cell));
            }
        }

        var (kept, repeatedRemoved, pageNumbersRemoved) = RemovePageFurniture(candidates, pagesWithText);
        List<RawBlock> raw = Classify(MergeLineMarkers(kept), Median(sizeHistogram));

        pagesWithoutText.AddRange(ImagePages(raw, pageImages));
        pagesWithoutText.Sort();

        var warnings = new List<string>();
        if (raw.Count > 0)
        {
            warnings.Add("PDF reading order and headings were inferred from the page layout and font sizes; verify complex layouts.");
        }

        if (pageNumbersRemoved > 0 || repeatedRemoved > 0)
        {
            warnings.Add(string.Create(CultureInfo.InvariantCulture,
                $"Removed {pageNumbersRemoved} page-number line(s) and {repeatedRemoved} repeated page header/footer line(s); the first occurrence of each repeated line was kept."));
        }

        if (rightToLeft)
        {
            warnings.Add("Right-to-left text was restored from the PDF's visual glyph order to reading order; verify mixed-direction lines.");
        }

        return new RawExtraction(EngineName, EngineVersion, pageCount, raw, warnings, pagesWithoutText, pagesWithoutText.Count > 0);
    }

    // ------------------------------------------------------------------ page furniture

    /// <summary>
    /// Removes text in the page margins (top/bottom 7.5 %, left/right 10 % — vertical running text) that is pagination
    /// ("Page 2 of 5", "- 3 -") or that repeats, digits ignored, on at least two pages and either half of the pages
    /// with text or at least three pages (running headers/footers, also chapter-specific ones). The first occurrence of
    /// a repeated header/footer is kept so that no distinct text (e.g. a classification marking) is lost.
    /// </summary>
    private static (List<Candidate> Kept, int RepeatedRemoved, int PageNumbersRemoved) RemovePageFurniture(List<Candidate> candidates, int pagesWithText)
    {
        var pagesByKey = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        foreach (Candidate c in candidates.Where(c => c.InMargin && c.Text.Length <= 150))
        {
            string key = FurnitureKey(c.Text);
            if (!pagesByKey.TryGetValue(key, out HashSet<int>? pages))
            {
                pagesByKey[key] = pages = [];
            }

            pages.Add(c.Page);
        }

        var kept = new List<Candidate>(candidates.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int repeated = 0, pageNumbers = 0;
        foreach (Candidate c in candidates)
        {
            if (c.InMargin && PageNumber().IsMatch(c.Text.Trim()))
            {
                pageNumbers++;
                continue;
            }

            if (c.InMargin && c.Text.Length <= 150 && pagesWithText >= 2)
            {
                string key = FurnitureKey(c.Text);
                int pages = pagesByKey[key].Count;
                // Running text repeats on half of the pages, or (chapter headers, long documents) on at least three.
                if (pages >= 2 && (pages * 2 >= pagesWithText || pages >= 3) && !seen.Add(key))
                {
                    repeated++;
                    continue;
                }
            }

            kept.Add(c);
        }

        return (kept, repeated, pageNumbers);
    }

    /// <summary>
    /// Conservative table reconstruction. The layout analyser often returns a table as one block per column, which
    /// separates every value from its row. Text lines of the page are grouped by baseline; a line is a table row when
    /// it holds cells from different blocks that do not overlap horizontally — three or more cells, or two cells of at
    /// most 30 characters (two columns of prose never qualify). A table is at least three consecutive rows with the
    /// same number of cells, and every block involved must lie (≥ 90 % of its lines) inside those rows; otherwise
    /// nothing is changed. Wrapped multi-line cells end the table (the remaining lines stay ordinary text).
    /// </summary>
    private static Dictionary<int, List<TableRowLines>> DetectTables(List<IReadOnlyList<TextLine>> groups, out HashSet<int> consumed)
    {
        consumed = [];
        var result = new Dictionary<int, List<TableRowLines>>();
        var lines = groups.SelectMany((lines, group) => lines.Select(line => (Group: group, Line: line)))
            .Where(x => !string.IsNullOrWhiteSpace(x.Line.Text)).ToList();
        if (lines.Count < 6)
        {
            return result;
        }

        double[] heights = [.. lines.Select(x => x.Line.BoundingBox.Height).Order()];
        double tolerance = Math.Max(1, heights[heights.Length / 2] * 0.35);
        var rows = new List<List<(int Group, TextLine Line)>>();
        foreach (var x in lines.OrderByDescending(x => x.Line.BoundingBox.Bottom))
        {
            if (rows.Count > 0 && Math.Abs(rows[^1][0].Line.BoundingBox.Bottom - x.Line.BoundingBox.Bottom) <= tolerance)
            {
                rows[^1].Add(x);
            }
            else
            {
                rows.Add([x]);
            }
        }

        static bool Tabular(List<(int Group, TextLine Line)> row)
        {
            if (row.Count < 2 || row.Select(c => c.Group).Distinct().Count() != row.Count)
            {
                return false;
            }

            var cells = row.OrderBy(c => c.Line.BoundingBox.Left).ToList();
            for (int i = 1; i < cells.Count; i++)
            {
                if (cells[i].Line.BoundingBox.Left < cells[i - 1].Line.BoundingBox.Right - 1)
                {
                    return false;
                }
            }

            return cells.Count >= 3 || cells.All(c => c.Line.Text.Trim().Length <= 30);
        }

        var lineCount = lines.GroupBy(x => x.Group).ToDictionary(g => g.Key, g => g.Count());
        for (int start = 0; start < rows.Count;)
        {
            if (!Tabular(rows[start]))
            {
                start++;
                continue;
            }

            int columns = rows[start].Count;
            int end = start;
            while (end < rows.Count && Tabular(rows[end]) && rows[end].Count == columns)
            {
                end++;
            }

            List<List<(int Group, TextLine Line)>> run = rows.GetRange(start, end - start);
            start = end;
            var members = run.SelectMany(r => r.Select(c => c.Group)).GroupBy(g => g).ToDictionary(g => g.Key, g => g.Count());
            if (run.Count < 3 || members.Keys.Any(consumed.Contains) || members.Any(m => m.Value < lineCount[m.Key] * 0.9))
            {
                continue;
            }

            result[members.Keys.Min()] = run.Select((row, index) => new TableRowLines(index,
                row.OrderBy(c => c.Line.BoundingBox.Left).Select(c => (IReadOnlyList<TextLine>)[c.Line]).ToList())).ToList();
            consumed.UnionWith(members.Keys);
        }

        return result;
    }

    private static string FurnitureKey(string text) =>
        WhiteSpace().Replace(Digits().Replace(text.Trim().ToLowerInvariant(), "#"), " ");

    /// <summary>
    /// Many generators draw a section number ("1.2", "A.5.1"), a control identifier ("AC-2", "IA-5(1)") or a bullet
    /// glyph as a separate text block beside its text. When such a marker-only block is immediately followed, on the
    /// same text line and to its right, by another block, the two are joined ("1.2 TARGET AUDIENCE", "• Item") so the
    /// heading keeps its number and the item its bullet. Nothing else is joined.
    /// </summary>
    private static List<Candidate> MergeLineMarkers(List<Candidate> candidates)
    {
        // The layout analyser does not always place the marker right before its text, so the target is found by
        // position: the nearest block to the right whose first line is the marker's line (on the same page).
        Candidate?[] result = [.. candidates];
        for (int i = 0; i < candidates.Count; i++)
        {
            Candidate c = candidates[i];
            string marker = c.Text.Trim();
            if (c.Lines != 1 || c.IsTableRow || !LineMarker().IsMatch(marker))
            {
                continue;
            }

            int target = -1;
            double best = c.FontSize * 8; // at most ~8 em between the marker and its text
            for (int j = i - 1; j >= 0 && candidates[j].Page == c.Page; j--)
            {
                Consider(j);
            }

            for (int j = i + 1; j < candidates.Count && candidates[j].Page == c.Page; j++)
            {
                Consider(j);
            }

            if (target >= 0)
            {
                Candidate next = result[target]!;
                result[target] = next with
                {
                    Text = marker + " " + next.Text,
                    Left = Math.Min(c.Left, next.Left),
                    Top = Math.Max(c.Top, next.Top),
                    Bottom = Math.Min(c.Bottom, next.Bottom),
                    IsList = next.IsList || BulletGlyph().IsMatch(marker)
                };
                result[i] = null;
            }

            void Consider(int j)
            {
                Candidate? other = result[j];
                double gap = other is null ? double.MaxValue : other.Left - c.Right;
                if (other is not null && !other.IsTableRow && gap >= -1 && gap < best && c.SameLine(other) &&
                    !LineMarker().IsMatch(other.Text.Trim()))
                {
                    best = gap;
                    target = j;
                }
            }
        }

        return [.. result.OfType<Candidate>()];
    }

    // ------------------------------------------------------------------ structure

    private static List<RawBlock> Classify(List<Candidate> candidates, double bodySize)
    {
        int count = candidates.Count;
        var isHeading = new bool[count];
        var depth = new int[count]; // section-number depth ("3.2" → 2), 0 when unnumbered
        for (int i = 0; i < count; i++)
        {
            isHeading[i] = !candidates[i].IsTableRow && IsHeading(candidates[i], bodySize, out depth[i]);
        }

        // Three or more heading-like blocks side by side on one text line are table header cells ("DATE  TYPE  PAGE"),
        // not section headings. (Two can be the headings of two columns, so they are kept.)
        for (int i = 0; i < count; i++)
        {
            if (!isHeading[i])
            {
                continue;
            }

            List<int> row = [i];
            for (int j = 0; j < count; j++)
            {
                if (j != i && isHeading[j] && candidates[j].Page == candidates[i].Page && candidates[i].SameLine(candidates[j]) &&
                    (candidates[j].Left >= candidates[i].Right || candidates[i].Left >= candidates[j].Right))
                {
                    row.Add(j);
                }
            }

            if (row.Count >= 3)
            {
                foreach (int k in row)
                {
                    isHeading[k] = false;
                    depth[k] = 0;
                }
            }
        }

        int title = FindTitle(candidates, isHeading, depth);
        int offset = title >= 0 ? 1 : 0;

        // A title set on several lines can be split into blocks: following unnumbered blocks in the same style,
        // directly below it on the same page, continue the title.
        var titleParts = new List<int>();
        if (title >= 0)
        {
            Candidate t = candidates[title];
            for (int k = title + 1; k < count && isHeading[k] && depth[k] == 0; k++)
            {
                Candidate previous = candidates[k - 1];
                Candidate next = candidates[k];
                if (next.Page != t.Page || Style(next) != Style(t) || previous.Bottom - next.Top > t.FontSize * 1.6)
                {
                    break;
                }

                titleParts.Add(k);
            }
        }

        // Typography of numbered headings tells the level of unnumbered headings that share it.
        var numberedStyleDepth = new Dictionary<(double, bool), int>();
        foreach (var group in Enumerable.Range(0, count).Where(i => isHeading[i] && depth[i] > 0 && i != title)
                     .GroupBy(i => Style(candidates[i])))
        {
            numberedStyleDepth[group.Key] = group.GroupBy(i => depth[i]).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First().Key;
        }

        List<(double Size, bool Bold)> unnumberedStyles = Enumerable.Range(0, count)
            .Where(i => isHeading[i] && depth[i] == 0 && i != title).Select(i => Style(candidates[i])).Distinct()
            .OrderByDescending(s => s.Item1).ThenByDescending(s => s.Item2).ToList();
        double maxNumberedSize = numberedStyleDepth.Count == 0 ? 0 : numberedStyleDepth.Keys.Max(k => k.Item1);

        var raw = new List<RawBlock>(count);
        int? previousLevel = null;
        var styleLevels = new Dictionary<(double, bool), int>();
        double previousSize = 0;
        for (int i = 0; i < count; i++)
        {
            Candidate c = candidates[i];
            if (i == title)
            {
                string titleText = string.Join(' ', new[] { c.Text }.Concat(titleParts.Select(k => candidates[k].Text)));
                raw.Add(new RawBlock(ContentBlockType.Heading, titleText, c.Page, HeadingLevel: 1, IsDocumentTitle: true));
                continue;
            }

            if (titleParts.Contains(i))
            {
                continue; // joined into the title above
            }

            if (!isHeading[i])
            {
                raw.Add(c.Table is { } cell
                    ? new RawBlock(ContentBlockType.TableRow, c.Text, c.Page, TableIndex: cell.TableIndex, RowIndex: cell.RowIndex, IsTableHeader: cell.IsHeader)
                    : new RawBlock(c.IsList || IsListItem(c.Text) ? ContentBlockType.ListItem : ContentBlockType.Paragraph, c.Text, c.Page));
                continue;
            }

            (double Size, bool Bold) style = Style(c);
            int level;
            if (depth[i] > 0)
            {
                level = depth[i] + offset;
            }
            else if (numberedStyleDepth.TryGetValue(style, out int sameStyleDepth))
            {
                level = sameStyleDepth + offset;
            }
            else if (numberedStyleDepth.Count == 0)
            {
                level = unnumberedStyles.IndexOf(style) + 1 + offset;
            }
            else if (style.Size > maxNumberedSize)
            {
                level = 1 + offset;
            }
            else
            {
                // Unnumbered heading in a numbered document with its own typography (e.g. control identifiers): the
                // first occurrence is a child of the previous heading when smaller, otherwise its sibling; every later
                // heading in that typography gets the same level, so levels do not drift through a long document.
                if (!styleLevels.TryGetValue(style, out level))
                {
                    level = previousLevel is { } p ? (c.FontSize < previousSize - 0.25 ? p + 1 : p) : 1 + offset;
                    styleLevels[style] = level;
                }
            }

            level = Math.Clamp(level, 1 + offset, 9);
            previousLevel = level;
            previousSize = c.FontSize;
            raw.Add(new RawBlock(ContentBlockType.Heading, c.Text, c.Page, HeadingLevel: level));
        }

        return raw;
    }

    private static (double, bool) Style(Candidate c) => (Math.Round(c.FontSize * 2) / 2, c.Bold);

    /// <summary>
    /// The title is an unnumbered heading among the first blocks of the first page with text, before any numbered
    /// heading, set in the largest heading type. It must be strictly larger than every other heading, or (when the
    /// document numbers its sections) at least as large and placed before the first numbered section. Otherwise no
    /// title is assumed.
    /// </summary>
    private static int FindTitle(List<Candidate> candidates, bool[] isHeading, int[] depth)
    {
        if (candidates.Count == 0)
        {
            return -1;
        }

        int firstPage = candidates[0].Page;
        int best = -1;
        for (int i = 0; i < candidates.Count && i < 6 && candidates[i].Page == firstPage; i++)
        {
            if (isHeading[i] && depth[i] > 0)
            {
                break;
            }

            if (isHeading[i] && (best < 0 || candidates[i].FontSize > candidates[best].FontSize + 0.25))
            {
                best = i;
            }
        }

        if (best < 0)
        {
            return -1;
        }

        double others = Enumerable.Range(0, candidates.Count).Where(i => isHeading[i] && i != best)
            .Select(i => candidates[i].FontSize).DefaultIfEmpty(0).Max();
        bool numbered = Enumerable.Range(0, candidates.Count).Any(i => isHeading[i] && depth[i] > 0);
        return candidates[best].FontSize > others + 0.5 || (numbered && candidates[best].FontSize >= others - 0.01) ? best : -1;
    }

    /// <summary>
    /// A heading is short, has no sentence-ending punctuation and is set larger than the body text, or bold at body
    /// size on a single line. Bold text that reads as a requirement (modal verbs such as "must"), list items,
    /// "Label: value" metadata lines and end-of-document markers are never headings.
    /// </summary>
    private static bool IsHeading(Candidate candidate, double bodySize, out int depth)
    {
        depth = 0;
        string text = candidate.Text.Trim();
        if (bodySize <= 0 || text.Length > 150 || candidate.Lines > 3 || !text.Any(char.IsLetter) ||
            text[^1] is '.' or ',' or ';' or ':' || IsListItem(text) || LabelValue().IsMatch(text) ||
            StructureRules.IsEndMarker(text))
        {
            return false;
        }

        Match numbered = SectionNumber().Match(text);
        int sectionDepth = numbered.Success ? numbered.Groups["n"].Value.Split('.', StringSplitOptions.RemoveEmptyEntries).Length
            : AnnexHeading().IsMatch(text) ? 1 : 0;
        bool larger = candidate.FontSize >= bodySize * 1.15;
        bool boldLine = candidate.Bold && candidate.FontSize >= bodySize * 0.95 && text.Length <= 100 &&
            candidate.Lines == 1 && text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 12 &&
            !StructureRules.ReadsAsRequirement(text);
        if (!larger && !boldLine)
        {
            return false;
        }

        depth = Math.Min(6, sectionDepth);
        return true;
    }

    // ------------------------------------------------------------------ text

    /// <summary>
    /// The layout segmenter can group a heading with the paragraph right below it. Lines are split into separate
    /// blocks where the font size changes by more than 15 % or the weight changes between bold and regular.
    /// </summary>
    private static IEnumerable<IReadOnlyList<TextLine>> SplitByTypography(IReadOnlyList<TextLine> lines)
    {
        var current = new List<TextLine>();
        (double Size, bool Bold)? previous = null;
        foreach (TextLine line in lines)
        {
            List<Letter> letters = Letters([line]);
            (double Size, bool Bold)? style = letters.Count == 0 ? null : (letters.Average(l => l.PointSize), letters.All(IsBold));
            if (style is { } s && previous is { } p && current.Count > 0 &&
                (Math.Abs(s.Size - p.Size) > p.Size * 0.15 || s.Bold != p.Bold))
            {
                yield return current;
                current = [];
            }

            current.Add(line);
            previous = style ?? previous;
        }

        if (current.Count > 0)
        {
            yield return current;
        }
    }

    private static List<Letter> Letters(IEnumerable<TextLine> lines) =>
        lines.SelectMany(l => l.Words).SelectMany(w => w.Letters).Where(l => !string.IsNullOrWhiteSpace(l.Value)).ToList();

    /// <summary>
    /// Wrapped lines are joined with spaces. A line break is kept before a list marker and after a line that ended
    /// well short of the block width (a hard break, e.g. "Policy ID: …" / "Version: …" metadata lines).
    /// </summary>
    private static bool OnSameBaseline(TextLine a, TextLine b)
    {
        double overlap = Math.Min(a.BoundingBox.Top, b.BoundingBox.Top) - Math.Max(a.BoundingBox.Bottom, b.BoundingBox.Bottom);
        double height = Math.Min(a.BoundingBox.Height, b.BoundingBox.Height);
        return height > 0 && overlap >= height * 0.5;
    }

    /// <summary>
    /// Line-level counterpart of <see cref="MergeLineMarkers"/>: the segmenter often stacks the bullets or enumerators
    /// of a list into one block and the item texts into another. Each marker-only line is attached, as a prefix, to the
    /// nearest line to its right on the same baseline (within about 8 em), and that line's block is split there so every
    /// marked item becomes its own block. Lines that find no partner stay as they are.
    /// </summary>
    private static List<IReadOnlyList<TextLine>> AttachLineMarkers(List<IReadOnlyList<TextLine>> groups, out Dictionary<TextLine, string> prefixes)
    {
        prefixes = [];
        var lists = groups.Select(g => g.ToList()).ToList();
        var starts = new HashSet<TextLine>();
        for (int g = 0; g < lists.Count; g++)
        {
            for (int i = 0; i < lists[g].Count; i++)
            {
                TextLine marker = lists[g][i];
                string text = marker.Text.Trim();
                if (text.Length == 0 || !LineMarker().IsMatch(text))
                {
                    continue;
                }

                TextLine? target = null;
                double best = Math.Max(1, marker.BoundingBox.Height) * 8;
                for (int h = 0; h < lists.Count; h++)
                {
                    foreach (TextLine candidate in lists[h])
                    {
                        double gap = candidate.BoundingBox.Left - marker.BoundingBox.Right;
                        if (!ReferenceEquals(candidate, marker) && gap >= -1 && gap < best && OnSameBaseline(marker, candidate) &&
                            !prefixes.ContainsKey(candidate) && !LineMarker().IsMatch(candidate.Text.Trim()))
                        {
                            best = gap;
                            target = candidate;
                        }
                    }
                }

                if (target is not null)
                {
                    prefixes[target] = text;
                    starts.Add(target);
                    lists[g].RemoveAt(i);
                    i--;
                }
            }
        }

        if (prefixes.Count == 0)
        {
            return groups;
        }

        var result = new List<IReadOnlyList<TextLine>>(lists.Count);
        foreach (List<TextLine> group in lists)
        {
            var current = new List<TextLine>();
            foreach (TextLine line in group)
            {
                if (starts.Contains(line) && current.Count > 0)
                {
                    result.Add(current);
                    current = [];
                }

                current.Add(line);
            }

            if (current.Count > 0)
            {
                result.Add(current);
            }
        }

        return result;
    }

    private static string LinesText(IReadOnlyList<TextLine> lines, ref bool rightToLeft, IReadOnlyDictionary<TextLine, string>? prefixes = null)
    {
        var builder = new StringBuilder();
        double widest = lines.Max(l => l.BoundingBox.Width);
        TextLine? previous = null;
        string previousText = string.Empty;
        foreach (TextLine line in lines)
        {
            string text = LineText(line, ref rightToLeft);
            if (prefixes is not null && prefixes.TryGetValue(line, out string? marker))
            {
                text = text.Length == 0 ? marker : marker + " " + text;
            }

            if (text.Length == 0)
            {
                continue;
            }

            if (builder.Length > 0)
            {
                // A hard break: the previous line ended well short of the block width, or both lines are metadata
                // fields ("Policy ID: …" then "Classification: …"), which often have similar widths.
                // Lines on the same baseline (parts of one visual line that the segmenter split) are always joined.
                bool sameBaseline = previous is not null && OnSameBaseline(previous, line);
                bool hardBreak = !sameBaseline && previous is not null && (previous.BoundingBox.Width < widest * 0.75 ||
                    (StructureRules.StartsWithLabel(text) && StructureRules.StartsWithLabel(previousText)));
                builder.Append(!sameBaseline && (hardBreak || ListMarker().IsMatch(text)) ? '\n' : ' ');
            }

            builder.Append(text);
            previous = line;
            previousText = text;
        }

        return builder.ToString();
    }

    /// <summary>
    /// Text of one line in reading order. PDF generators draw right-to-left scripts glyph by glyph from left to
    /// right (visual order), so the letters of an Arabic or Hebrew word are read from right to left and, on a line
    /// whose base direction is right-to-left, the words too; runs of left-to-right words (Latin, numbers) keep
    /// their order. Lines without right-to-left letters are returned unchanged.
    /// </summary>
    private static string LineText(TextLine line, ref bool rightToLeft)
    {
        List<Word> words = line.Words.Where(w => !string.IsNullOrWhiteSpace(w.Text)).ToList();
        if (!words.Any(w => w.Letters.Any(l => IsRightToLeft(l.Value))))
        {
            return line.Text.Trim();
        }

        rightToLeft = true;
        int rtl = words.Sum(w => w.Letters.Count(l => IsRightToLeft(l.Value)));
        int ltr = words.Sum(w => w.Letters.Count(l => l.Value.Length > 0 && char.IsLetter(l.Value[0]) && !IsRightToLeft(l.Value)));
        bool rtlBase = rtl >= ltr;
        var items = words.Select(w => (Word: w, Rtl: w.Letters.Any(l => IsRightToLeft(l.Value)))).ToList();
        items = rtlBase
            ? [.. items.OrderByDescending(i => i.Word.BoundingBox.Centroid.X)]
            : [.. items.OrderBy(i => i.Word.BoundingBox.Centroid.X)];

        // Reverse runs of words whose direction is opposite to the base direction back to their own order.
        for (int start = 0; start < items.Count;)
        {
            if (items[start].Rtl == rtlBase)
            {
                start++;
                continue;
            }

            int end = start;
            while (end < items.Count && items[end].Rtl != rtlBase)
            {
                end++;
            }

            items.Reverse(start, end - start);
            start = end;
        }

        return string.Join(' ', items.Select(i => i.Rtl
            ? string.Concat(i.Word.Letters.OrderByDescending(l => l.BoundingBox.Centroid.X).Select(l => l.Value))
            : i.Word.Text));
    }

    /// <summary>
    /// Some generators (e.g. the RFC Editor's PDFs) draw runs such as URLs, references and italic titles letter by letter
    /// from right to left, and the word extractor keeps that drawing order, so the word text comes out reversed
    /// ("koobdnaH"). A horizontal left-to-right word whose letters run strictly right to left is put back in visual
    /// order. Right-to-left script words are left alone (<see cref="LineText"/> orders them).
    /// </summary>
    private static Word InVisualOrder(Word word)
    {
        IReadOnlyList<Letter> letters = word.Letters;
        if (letters.Count < 2 || word.TextOrientation != TextOrientation.Horizontal || letters.Any(l => IsRightToLeft(l.Value)))
        {
            return word;
        }

        for (int i = 1; i < letters.Count; i++)
        {
            if (letters[i].StartBaseLine.X >= letters[i - 1].StartBaseLine.X)
            {
                return word;
            }
        }

        return new Word([.. letters.Reverse()]);
    }

    private static (int Count, double Coverage) ImageCoverage(Page page)
    {
        double area = Math.Max(1, page.Width * page.Height);
        int count = 0;
        double covered = 0;
        foreach (IPdfImage image in page.GetImages())
        {
            count++;
            covered += Math.Max(0, image.BoundingBox.Width) * Math.Max(0, image.BoundingBox.Height);
        }

        return (count, Math.Min(1, covered / area));
    }

    /// <summary>Pages with text whose content is nevertheless mostly images of text (see the ImagePage constants).</summary>
    private static IEnumerable<int> ImagePages(IReadOnlyList<RawBlock> blocks, IReadOnlyDictionary<int, (int Count, double Coverage)> pageImages)
    {
        Dictionary<int, int> body = blocks.Where(b => b.PageNumber is not null).GroupBy(b => b.PageNumber!.Value)
            .ToDictionary(g => g.Key, g => g.Sum(b => b.Text.Length));
        return pageImages
            .Where(p => body.GetValueOrDefault(p.Key) < ImagePageMaximumBodyCharacters &&
                        (p.Value.Coverage >= ImagePageMinimumCoverage || p.Value.Count >= ImagePageMinimumImages))
            .Select(p => p.Key);
    }

    private static bool IsRightToLeft(string value) => value.Length > 0 && value[0] is
        (>= (char)0x0590 and <= (char)0x08FF) or (>= (char)0xFB1D and <= (char)0xFDFF) or (>= (char)0xFE70 and <= (char)0xFEFF);

    private static bool IsListItem(string text) => ListMarker().IsMatch(text.TrimStart());

    private static bool IsBold(Letter letter) =>
        letter.FontDetails?.IsBold == true ||
        (letter.FontName?.Contains("Bold", StringComparison.OrdinalIgnoreCase) ?? false) ||
        (letter.FontName?.Contains("Black", StringComparison.OrdinalIgnoreCase) ?? false);

    private static double Median(Dictionary<int, long> histogram)
    {
        long total = histogram.Values.Sum();
        if (total == 0)
        {
            return 0;
        }

        long running = 0;
        foreach (var (key, count) in histogram.OrderBy(p => p.Key))
        {
            running += count;
            if (running * 2 >= total)
            {
                return key / 10.0;
            }
        }

        return 0;
    }

    private static DocumentExtractionException PasswordProtected(Exception? inner) =>
        new(ProcessingFailureCode.PasswordProtected,
            "The PDF is encrypted or password-protected. Protected PDFs are not processed; upload an unprotected copy.", inner);

    // Bullets (•, ▪, ◦, -, *, –) or "a)", "1)", "(i)" style markers followed by whitespace.
    [GeneratedRegex(@"^(?:[•▪◦‣⁃\-\*–]|\(?[0-9a-zA-Z]{1,3}\))\s", RegexOptions.CultureInvariant)]
    private static partial Regex ListMarker();

    // "3", "3.2", "3.2.1", annex clauses "A.5", "A.5.1", optionally followed by a dot, then whitespace and text.
    [GeneratedRegex(@"^(?<n>(?:[A-Z]\.)?\d{1,3}(?:\.\d{1,3}){0,5})\.?\s+\S", RegexOptions.CultureInvariant)]
    private static partial Regex SectionNumber();

    // "Annex A", "Appendix B", "ANNEX C (normative)", "Appendix 2." — a top-level part of the document.
    [GeneratedRegex(@"^(?:annex|appendix|attachment|schedule)\s+[A-Z0-9]{1,3}\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex AnnexHeading();

    // A block that is only a section number, an annex clause, a control identifier ("AC-2", "IA-5(1)"), an
    // enumerator ("a.", "(c)", "(1)") or a bullet glyph.
    [GeneratedRegex(@"^(?:\(?[a-z0-9]{1,3}[.)]|\d{1,3}(?:\.\d{1,3}){0,5}\.?|[A-Z]\.\d{1,3}(?:\.\d{1,3}){0,4}\.?|[A-Z]{1,4}-\d{1,3}(?:\(\d{1,3}\))?|[•▪◦‣⁃·o\-–*])$", RegexOptions.CultureInvariant)]
    private static partial Regex LineMarker();

    [GeneratedRegex(@"^[•▪◦‣⁃·o\-–*]$", RegexOptions.CultureInvariant)]
    private static partial Regex BulletGlyph();

    // "Policy ID: X", "Effective date: 1 March" — a short label, a colon and a value on the same line.
    [GeneratedRegex(@"^[\p{L}][\p{L}\p{M}\p{Nd} ./&'()-]{0,40}:\s*\S", RegexOptions.CultureInvariant)]
    private static partial Regex LabelValue();

    // "12", "Page 3", "Page 3 of 9", "3 / 9", "- 3 -", "p. 3", Arabic "صفحة 3 من 9"; pipeline 2.3: front-matter roman
    // numerals ("iv", "XII") and section-prefixed labels ("G-1", "ES-2", "3-14"). Applied to page-margin lines only.
    [GeneratedRegex(@"^(?:(?:page|p\.|pg\.?|صفحة)\s*)?\d{1,4}(?:\s*(?:of|/|من)\s*\d{1,4})?$|^[-–—]\s*\d{1,4}\s*[-–—]$" +
                    @"|^(?=[ivxlc]{1,8}$)c{0,3}(?:xc|xl|l?x{0,3})(?:ix|iv|v?i{0,3})$|^(?:[A-Z]{1,3}|\d{1,2})-\d{1,4}$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex PageNumber();

    [GeneratedRegex(@"\d+", RegexOptions.CultureInvariant)]
    private static partial Regex Digits();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhiteSpace();
}
