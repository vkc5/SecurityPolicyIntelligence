using SecurityPolicy.Domain.Processing;

namespace SecurityPolicy.Application.Processing;

/// <summary>A normalized block with its position in the normalized document text.</summary>
/// <param name="HeadingBlockPath">Block indexes of the headings in <paramref name="HeadingPath"/> (same order).</param>
/// <param name="SectionBlockIndex">Block index of the heading that owns this block (itself for a heading); null before the first heading.</param>
public sealed record NormalizedBlock(
    int BlockIndex,
    ContentBlockType Type,
    string Text,
    int? PageNumber,
    int? HeadingLevel,
    string? SectionHeading,
    string[] HeadingPath,
    int? ParagraphIndex,
    int? TableIndex,
    int? RowIndex,
    int StartOffset,
    int EndOffset,
    bool IsTableHeader = false,
    int[]? HeadingBlockPath = null,
    int? SectionBlockIndex = null,
    double? OcrConfidence = null);

/// <summary>
/// The normalized content of one document version. <see cref="Text"/> is the coordinate system for every offset:
/// the block texts in order, separated by <see cref="BlockSeparator"/>. It is reproducible from the stored blocks
/// and is therefore not persisted separately.
/// </summary>
public sealed record NormalizedContent(string Text, IReadOnlyList<NormalizedBlock> Blocks)
{
    public const string BlockSeparator = "\n\n";

    /// <summary>Block index of the document title, the root of every heading path; null when no title was detected.</summary>
    public int? TitleBlockIndex { get; init; }

    /// <summary>Title, identifier and version declared in the document's front matter (each only when detected).</summary>
    public DetectedDocumentMetadata Metadata { get; init; } = new(null, null, null);

    /// <summary>Heading-path length of front matter: 1 under a title (path = [title]), otherwise 0 (no heading yet).</summary>
    public int RootDepth => TitleBlockIndex is null ? 0 : 1;
}

/// <summary>
/// Normalizes raw extractor blocks, drops blocks that are empty after normalization, derives the heading hierarchy
/// and assigns block indexes and offsets. Fails (never truncates) when the configured limits are exceeded.
/// <list type="bullet">
/// <item>The document title (flagged by the extractor, or the first heading when it is the only heading at the
/// top level) becomes the root of every heading path; headings after it are kept below it.</item>
/// <item>End-of-document markers ("End of Policy") are kept as text but never treated as section headings.</item>
/// <item>The policy identifier and version declared in the front matter (before the first section) are detected
/// from "Label: value" lines and two-cell metadata table rows.</item>
/// </list>
/// </summary>
public static class ContentAssembler
{
    public const int MaximumHeadingLength = 300;
    private const int MetadataSearchBlocks = 25;

    public static NormalizedContent Assemble(IReadOnlyList<RawBlock> rawBlocks, ExtractionLimits limits)
    {
        int titleRaw = FindTitle(rawBlocks);
        var blocks = new List<NormalizedBlock>(rawBlocks.Count);
        var text = new System.Text.StringBuilder();
        var headings = new List<(int Level, string Text, int BlockIndex)>();
        int? titleBlock = null;
        int? titleLevel = null;

        for (int r = 0; r < rawBlocks.Count; r++)
        {
            RawBlock raw = rawBlocks[r];
            ContentBlockType type = raw.Type == ContentBlockType.Heading && r != titleRaw && StructureRules.IsEndMarker(raw.Text)
                ? ContentBlockType.Paragraph
                : raw.Type;
            bool isHeading = type == ContentBlockType.Heading;
            string normalized = isHeading || type == ContentBlockType.TableRow
                ? TextNormalizer.NormalizeInline(raw.Text)
                : TextNormalizer.Normalize(raw.Text);
            if (normalized.Length == 0)
            {
                continue;
            }

            int? level = null;
            if (isHeading)
            {
                level = Math.Clamp(raw.HeadingLevel ?? 1, 1, 9);
                if (r == titleRaw)
                {
                    titleBlock = blocks.Count;
                    titleLevel = level;
                }
                else if (titleLevel is { } root && level <= root)
                {
                    // Nothing outranks the document title: a heading at or above its level is a top-level section.
                    level = Math.Min(9, root + 1);
                }

                while (headings.Count > 0 && headings[^1].Level >= level)
                {
                    headings.RemoveAt(headings.Count - 1);
                }

                string headingText = normalized.Length <= MaximumHeadingLength ? normalized : normalized[..MaximumHeadingLength];
                headings.Add((level.Value, headingText, blocks.Count));
            }

            if (blocks.Count > 0)
            {
                text.Append(NormalizedContent.BlockSeparator);
            }

            int start = text.Length;
            text.Append(normalized);
            if (text.Length > limits.MaximumCharacters)
            {
                throw new DocumentExtractionException(ProcessingFailureCode.ProcessingLimitExceeded,
                    $"The extracted text exceeds the configured limit of {limits.MaximumCharacters:N0} characters. Nothing was published.");
            }

            if (blocks.Count >= limits.MaximumBlocks)
            {
                throw new DocumentExtractionException(ProcessingFailureCode.ProcessingLimitExceeded,
                    $"The document contains more than the configured limit of {limits.MaximumBlocks:N0} content blocks. Nothing was published.");
            }

            string[] path = headings.Select(h => h.Text).ToArray();
            int[] blockPath = headings.Select(h => h.BlockIndex).ToArray();
            blocks.Add(new NormalizedBlock(blocks.Count, type, normalized, raw.PageNumber, level,
                path.Length == 0 ? null : path[^1], path, raw.ParagraphIndex, raw.TableIndex, raw.RowIndex, start, text.Length,
                raw.IsTableHeader && type == ContentBlockType.TableRow, blockPath, blockPath.Length == 0 ? null : blockPath[^1], raw.OcrConfidence));
        }

        return new NormalizedContent(text.ToString(), blocks)
        {
            TitleBlockIndex = titleBlock,
            Metadata = DetectMetadata(blocks, titleBlock)
        };
    }

    /// <summary>
    /// Metadata tables hold label/value pairs per row ("Policy ID | POL-1" or "Policy ID | POL-1 | Version | 1.0"); each pair
    /// becomes a "Label: value" line. Rows with an odd number of cells, or more than three pairs, are not metadata.
    /// </summary>
    private static IEnumerable<string> TableFields(string row)
    {
        string[] cells = row.Split(" | ");
        if (cells.Length is < 2 or > 6 || cells.Length % 2 != 0)
        {
            yield break;
        }

        for (int i = 0; i < cells.Length; i += 2)
        {
            yield return $"{cells[i].Trim()}: {cells[i + 1].Trim()}";
        }
    }

    /// <summary>
    /// The raw index of the document title: the first block the extractor flagged as title, otherwise the first
    /// heading when it is the only heading at the highest level and other headings follow it (e.g. one Heading 1
    /// above Heading 2 sections). Returns -1 when the document has no recognisable title.
    /// </summary>
    private static int FindTitle(IReadOnlyList<RawBlock> blocks)
    {
        for (int i = 0; i < blocks.Count; i++)
        {
            if (blocks[i].IsDocumentTitle && blocks[i].Type == ContentBlockType.Heading)
            {
                return i;
            }
        }

        var headings = blocks.Select((b, i) => (Block: b, Index: i))
            .Where(h => h.Block.Type == ContentBlockType.Heading && !StructureRules.IsEndMarker(h.Block.Text) &&
                        !string.IsNullOrWhiteSpace(h.Block.Text))
            .ToList();
        if (headings.Count < 2)
        {
            return -1;
        }

        int top = headings.Min(h => h.Block.HeadingLevel ?? 1);
        var first = headings[0];
        return (first.Block.HeadingLevel ?? 1) == top && headings.Count(h => (h.Block.HeadingLevel ?? 1) == top) == 1 ? first.Index : -1;
    }

    /// <summary>
    /// Front-matter metadata: lines before the first section heading (or the first blocks when there is none).
    /// Only explicit "Label: value" lines are used, so ordinary sentences never produce metadata.
    /// </summary>
    private static DetectedDocumentMetadata DetectMetadata(List<NormalizedBlock> blocks, int? titleBlock)
    {
        string? identifier = null;
        string? version = null;
        foreach (NormalizedBlock block in blocks.Take(MetadataSearchBlocks))
        {
            if (block.Type == ContentBlockType.Heading && block.BlockIndex != titleBlock)
            {
                break; // the first section starts: no more front matter
            }

            IEnumerable<string> lines = block.Type == ContentBlockType.TableRow ? TableFields(block.Text) : block.Text.Split('\n');
            foreach (string line in lines)
            {
                identifier ??= StructureRules.DeclaredIdentifier(line);
                version ??= StructureRules.DeclaredVersion(line);
            }
        }

        return new DetectedDocumentMetadata(titleBlock is { } t ? blocks[t].Text : null, identifier, version);
    }
}
