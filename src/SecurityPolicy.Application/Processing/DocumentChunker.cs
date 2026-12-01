using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SecurityPolicy.Domain.Processing;

namespace SecurityPolicy.Application.Processing;

/// <param name="MinimumTokens">
/// A section whose text (headings excluded) is below this estimate is merged with the following section, or with the
/// previous chunk at the end of the document, instead of becoming a fragment.
/// </param>
public sealed record ChunkingOptions(int TargetTokens, int MaximumTokens, int OverlapTokens, int MinimumTokens = 12);

public sealed record ChunkDraft(
    int ChunkIndex,
    string Text,
    int EstimatedTokenCount,
    string? SectionHeading,
    string[] HeadingPath,
    int? StartPage,
    int? EndPage,
    int FirstBlockIndex,
    int LastBlockIndex,
    int? FirstParagraphIndex,
    int? LastParagraphIndex,
    int StartOffset,
    int EndOffset,
    string ContentHash,
    ChunkStructure Structure);

/// <summary>
/// Deterministic, structure-aware chunking (see docs/architecture/document-chunking.md).
/// <list type="bullet">
/// <item>Blocks are split into segments: sentences for paragraphs and list items; headings and table rows stay whole.
/// A segment above the maximum is split at whitespace, and a single over-long word at text-element boundaries.</item>
/// <item><b>Sections.</b> At every heading the open chunk ends, except when (a) it holds less than MinimumTokens of
/// text (a fragment: merged forward), or (b) the new heading is a subsection of the same top-level section as the
/// chunk and the whole subsection still fits the target — related subsections such as "2.1 Rules" and
/// "2.2 Exceptions" stay together. Unrelated top-level sections are never combined just to fill the target. Front
/// matter (title and metadata before the first section) is a chunk of its own.</item>
/// <item><b>Long content.</b> When the target would be exceeded the chunk ends at the best boundary: a section
/// heading, else a block boundary, else a sentence boundary (at least half the target). Boundaries are never placed
/// inside a small table or between an introductory sentence ("… the following:") and its first item, nor right
/// before a qualifying sentence ("Exception: …", "However, …", "unless …").</item>
/// <item><b>Overlap.</b> A chunk continuing the same section starts with whole trailing sentences of the previous
/// chunk (up to OverlapTokens). There is never overlap across sections. No chunk exceeds MaximumTokens.</item>
/// <item><b>Citations.</b> Each chunk lists every section it covers (<see cref="ChunkStructure"/>), with exact offsets,
/// and the table rows it covers with their column header row.</item>
/// <item>Every chunk's text is exactly NormalizedContent.Text[StartOffset..EndOffset]; every non-whitespace
/// character belongs to at least one chunk (no content loss), and no chunk is empty.</item>
/// </list>
/// </summary>
public static class DocumentChunker
{
    private sealed record Segment(int Start, int End, int Tokens, int BlockIndex, bool BlockStart, bool IsHeading, int Group, bool Qualifier);

    /// <summary>Document-wide section facts computed once per document.</summary>
    private sealed class Layout
    {
        private readonly NormalizedContent content;
        private readonly int[] blockTokens;
        private readonly Dictionary<int, int> tableHeaders = [];

        public Layout(NormalizedContent content, List<Segment> segments)
        {
            this.content = content;
            blockTokens = new int[content.Blocks.Count];
            foreach (Segment segment in segments)
            {
                blockTokens[segment.BlockIndex] += segment.Tokens;
            }

            foreach (NormalizedBlock block in content.Blocks.Where(b => b.IsTableHeader && b.TableIndex is not null))
            {
                tableHeaders.TryAdd(block.TableIndex!.Value, block.BlockIndex);
            }
        }

        public IReadOnlyList<NormalizedBlock> Blocks => content.Blocks;

        public int Root => content.RootDepth;

        public int[] Path(int block) => content.Blocks[block].HeadingBlockPath ?? [];

        /// <summary>The heading block that owns a block, or -1 before the first heading.</summary>
        public int Owner(int block) => content.Blocks[block].SectionBlockIndex ?? -1;

        /// <summary>Title and metadata before the first section (heading path no deeper than the title).</summary>
        public bool IsFrontMatter(int block) => Path(block).Length <= Root;

        /// <summary>
        /// True when <paramref name="heading"/> opens a subsection of the same top-level section as
        /// <paramref name="anchor"/> (e.g. "2.2" after content of "2" or "2.1"), not a new top-level section.
        /// </summary>
        public bool Related(int anchor, int heading)
        {
            int[] a = Path(anchor);
            int[] b = Path(heading);
            return a.Length > Root && b.Length > Root + 1 && a[Root] == b[Root];
        }

        /// <summary>Tokens of a heading's own text, up to the next heading of any level.</summary>
        public int OwnTokens(int heading)
        {
            int total = blockTokens[heading];
            for (int i = heading + 1; i < blockTokens.Length && content.Blocks[i].Type != ContentBlockType.Heading; i++)
            {
                total += blockTokens[i];
            }

            return total;
        }

        /// <summary>Exclusive end block of the whole section owned by <paramref name="owner"/> (including subsections).</summary>
        public int SectionEnd(int owner)
        {
            int level = owner >= 0 ? content.Blocks[owner].HeadingLevel ?? 1 : 0;
            for (int i = owner + 1; i < content.Blocks.Count; i++)
            {
                NormalizedBlock block = content.Blocks[i];
                if (block.Type == ContentBlockType.Heading && (owner < 0 || (block.HeadingLevel ?? 1) <= level))
                {
                    return i;
                }
            }

            return content.Blocks.Count;
        }

        public int SectionTokens(int owner, int end)
        {
            int total = 0;
            for (int i = Math.Max(0, owner); i < end; i++)
            {
                total += blockTokens[i];
            }

            return total;
        }

        public int? TableHeader(int table) => tableHeaders.TryGetValue(table, out int block) ? block : null;
    }

    public static IReadOnlyList<ChunkDraft> Chunk(NormalizedContent content, ChunkingOptions options)
    {
        if (options.TargetTokens < 1 || options.MaximumTokens < options.TargetTokens || options.OverlapTokens < 0 ||
            options.OverlapTokens * 2 > options.TargetTokens || options.MinimumTokens < 0 || options.MinimumTokens * 2 > options.TargetTokens)
        {
            throw new ArgumentException("Invalid chunking options.", nameof(options));
        }

        List<Segment> segments = Segments(content, options);
        var layout = new Layout(content, segments);
        var pieces = new List<(List<Segment> Items, int Overlap)>();
        var current = new List<Segment>();
        int overlapCount = 0; // leading segments of `current` copied from the previous chunk

        void Emit(List<Segment> items, int leadingOverlap)
        {
            if (items.Count > leadingOverlap)
            {
                pieces.Add((items, leadingOverlap));
            }
        }

        foreach (Segment segment in segments)
        {
            if (segment.IsHeading && segment.BlockStart && current.Count > overlapCount &&
                BreaksBefore(current, overlapCount, segment, layout, options))
            {
                Emit(current, overlapCount);
                current = [];
                overlapCount = 0;
            }

            if (Tokens(current) + segment.Tokens > options.TargetTokens && current.Count > overlapCount)
            {
                int split = ChooseSplit(current, overlapCount, segment, options);
                List<Segment> carried = current.GetRange(split, current.Count - split);
                if (Tokens(carried) + segment.Tokens > options.MaximumTokens)
                {
                    split = current.Count;
                    carried = [];
                }

                List<Segment> emitted = current.GetRange(0, split);
                Emit(emitted, overlapCount);
                List<Segment> overlap = Overlap(emitted, overlapCount, carried.Count > 0 ? carried[0] : segment, layout, options);
                while (overlap.Count > 0 && Tokens(overlap) + Tokens(carried) + segment.Tokens > options.MaximumTokens)
                {
                    overlap.RemoveAt(0);
                }

                current = [.. overlap, .. carried];
                overlapCount = overlap.Count;
            }

            current.Add(segment);
        }

        Emit(current, overlapCount);
        MergeTinyTail(pieces, layout, options);
        return pieces.Select((piece, index) => Build(content, layout, piece.Items, piece.Overlap, index)).ToList();
    }

    private static int Tokens(IEnumerable<Segment> items) => items.Sum(s => s.Tokens);

    /// <summary>Whether the open chunk ends before the section that <paramref name="heading"/> opens.</summary>
    private static bool BreaksBefore(List<Segment> current, int overlapCount, Segment heading, Layout layout, ChunkingOptions options)
    {
        List<Segment> fresh = current.GetRange(overlapCount, current.Count - overlapCount);
        int text = fresh.Where(s => !s.IsHeading).Sum(s => s.Tokens);
        if (fresh.All(s => layout.IsFrontMatter(s.BlockIndex)))
        {
            // Front matter (running header, title, metadata) stays together and stands alone once it has text; a
            // bare title leads the first section.
            return text > 0 && !layout.IsFrontMatter(heading.BlockIndex);
        }

        if (text < options.MinimumTokens)
        {
            return false; // a fragment (e.g. a heading with one short line) is merged forward
        }

        Segment anchor = fresh.First(s => !layout.IsFrontMatter(s.BlockIndex));
        return !(layout.Related(anchor.BlockIndex, heading.BlockIndex) &&
                 Tokens(fresh) + layout.OwnTokens(heading.BlockIndex) <= options.TargetTokens);
    }

    /// <summary>
    /// Index in <paramref name="current"/> where the emitted chunk ends (exclusive). Preference: the latest section
    /// heading boundary; else the latest block boundary leaving at least half the target; else the latest sentence
    /// boundary leaving at least half the target; else the latest permitted boundary leaving at least MinimumTokens;
    /// else everything before <paramref name="incoming"/>. Boundaries
    /// inside a keep-together group, before a qualifier or right after a heading are not used.
    /// </summary>
    private static int ChooseSplit(List<Segment> current, int overlapCount, Segment incoming, ChunkingOptions options)
    {
        int heading = -1, block = -1, sentence = -1, any = -1;
        int running = current[overlapCount].Tokens;
        for (int k = overlapCount + 1; k <= current.Count; k++)
        {
            Segment previous = current[k - 1];
            Segment next = k < current.Count ? current[k] : incoming;
            if (!previous.IsHeading)
            {
                if (next.IsHeading && next.BlockStart)
                {
                    if (running >= options.MinimumTokens)
                    {
                        heading = k;
                    }
                }
                else if (!(next.Group >= 0 && next.Group == previous.Group) && !next.Qualifier && running >= options.MinimumTokens)
                {
                    any = k;
                    if (running * 2 >= options.TargetTokens)
                    {
                        sentence = k;
                        if (next.BlockStart)
                        {
                            block = k;
                        }
                    }
                }
            }

            if (k < current.Count)
            {
                running += current[k].Tokens;
            }
        }

        int split = heading > 0 ? heading : block > 0 ? block : sentence > 0 ? sentence : any > 0 ? any : current.Count;

        // A heading must lead the following content, not trail the previous chunk.
        while (split - 1 > overlapCount && current[split - 1].IsHeading)
        {
            split--;
        }

        return split;
    }

    /// <summary>Whole trailing segments of the same section as <paramref name="next"/>, within the overlap budget.</summary>
    private static List<Segment> Overlap(List<Segment> emitted, int overlapCount, Segment next, Layout layout, ChunkingOptions options)
    {
        var overlap = new List<Segment>();
        if (next.IsHeading)
        {
            return overlap; // a new section starts: no context is carried across sections
        }

        int section = layout.Owner(next.BlockIndex);
        int budget = options.OverlapTokens;
        for (int i = emitted.Count - 1; i >= overlapCount && budget > 0; i--)
        {
            Segment s = emitted[i];
            if (s.Tokens > budget || s.IsHeading || layout.Owner(s.BlockIndex) != section)
            {
                break;
            }

            overlap.Insert(0, s);
            budget -= s.Tokens;
        }

        return overlap;
    }

    /// <summary>A final chunk with less than MinimumTokens of text joins the previous chunk when the result fits the target.</summary>
    private static void MergeTinyTail(List<(List<Segment> Items, int Overlap)> pieces, Layout layout, ChunkingOptions options)
    {
        if (pieces.Count < 2)
        {
            return;
        }

        var (lastItems, lastOverlap) = pieces[^1];
        var (previousItems, previousOverlap) = pieces[^2];
        List<Segment> fresh = lastItems.GetRange(lastOverlap, lastItems.Count - lastOverlap);
        if (fresh.Where(s => !s.IsHeading).Sum(s => s.Tokens) >= options.MinimumTokens ||
            previousItems.Skip(previousOverlap).All(s => layout.IsFrontMatter(s.BlockIndex)) ||
            Tokens(previousItems) + Tokens(fresh) > options.TargetTokens)
        {
            return;
        }

        pieces[^2] = ([.. previousItems, .. fresh], previousOverlap);
        pieces.RemoveAt(pieces.Count - 1);
    }

    private static ChunkDraft Build(NormalizedContent content, Layout layout, List<Segment> items, int leadingOverlap, int index)
    {
        int start = items[0].Start;
        int end = items[^1].End;
        string text = content.Text[start..end];
        int firstBlock = items[0].BlockIndex;
        int lastBlock = items[^1].BlockIndex;
        var (startPage, endPage, firstParagraph, lastParagraph) = Locations(content, firstBlock, lastBlock);

        var sections = new List<ChunkSection>();
        for (int i = 0; i < items.Count;)
        {
            int owner = layout.Owner(items[i].BlockIndex);
            int j = i;
            while (j < items.Count && layout.Owner(items[j].BlockIndex) == owner)
            {
                j++;
            }

            int sectionEnd = layout.SectionEnd(owner);
            int s = items[i].Start, e = items[j - 1].End;
            var (sp, ep, fp, lp) = Locations(content, items[i].BlockIndex, items[j - 1].BlockIndex);
            NormalizedBlock? heading = owner >= 0 ? content.Blocks[owner] : null;
            sections.Add(new ChunkSection(heading?.HeadingPath ?? [], heading?.HeadingLevel, heading?.BlockIndex, sectionEnd,
                layout.SectionTokens(owner, sectionEnd), items[i].BlockIndex, items[j - 1].BlockIndex, s, e, sp, ep, fp, lp,
                TokenEstimator.Estimate(content.Text.AsSpan(s, e - s)), layout.IsFrontMatter(items[i].BlockIndex), j <= leadingOverlap));
            i = j;
        }

        int primary = -1;
        for (int i = 0; i < sections.Count; i++)
        {
            if (!sections[i].IsOverlapOnly && (primary < 0 || sections[i].EstimatedTokens > sections[primary].EstimatedTokens))
            {
                primary = i;
            }
        }

        var tables = items.Select(s => content.Blocks[s.BlockIndex])
            .Where(b => b.Type == ContentBlockType.TableRow && b.TableIndex is not null && b.RowIndex is not null)
            .DistinctBy(b => b.BlockIndex)
            .GroupBy(b => b.TableIndex!.Value)
            .Select(g =>
            {
                int? header = layout.TableHeader(g.Key);
                return new ChunkTable(g.Key, g.Min(b => b.RowIndex!.Value), g.Max(b => b.RowIndex!.Value),
                    header is { } h ? content.Blocks[h].RowIndex : null, header is { } hb ? content.Blocks[hb].Text : null,
                    header is { } inChunk && g.Any(b => b.BlockIndex == inChunk));
            })
            .ToList();

        ChunkSection main = sections[primary];
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        return new ChunkDraft(index, text, TokenEstimator.Estimate(text), main.Heading, [.. main.HeadingPath],
            startPage, endPage, firstBlock, lastBlock, firstParagraph, lastParagraph, start, end, hash,
            new ChunkStructure(items[leadingOverlap].Start, primary, sections, tables));
    }

    private static (int? StartPage, int? EndPage, int? FirstParagraph, int? LastParagraph) Locations(NormalizedContent content, int first, int last)
    {
        IEnumerable<NormalizedBlock> covered = content.Blocks.Skip(first).Take(last - first + 1);
        int[] pages = covered.Where(b => b.PageNumber is not null).Select(b => b.PageNumber!.Value).ToArray();
        int[] paragraphs = covered.Where(b => b.ParagraphIndex is not null).Select(b => b.ParagraphIndex!.Value).ToArray();
        return (pages.Length == 0 ? null : pages.Min(), pages.Length == 0 ? null : pages.Max(),
            paragraphs.Length == 0 ? null : paragraphs.Min(), paragraphs.Length == 0 ? null : paragraphs.Max());
    }

    private static List<Segment> Segments(NormalizedContent content, ChunkingOptions options)
    {
        int[] groups = Groups(content, options);
        var segments = new List<Segment>();
        foreach (NormalizedBlock block in content.Blocks)
        {
            bool heading = block.Type == ContentBlockType.Heading;
            IEnumerable<(int Start, int End)> pieces = heading || block.Type == ContentBlockType.TableRow
                ? [(0, block.Text.Length)]
                : Sentences(block.Text);
            bool first = true;
            foreach (var (start, end) in pieces)
            {
                foreach (var (s, e) in Bounded(block.Text, start, end, options.MaximumTokens))
                {
                    ReadOnlySpan<char> piece = block.Text.AsSpan(s, e - s);
                    segments.Add(new Segment(block.StartOffset + s, block.StartOffset + e, TokenEstimator.Estimate(piece),
                        block.BlockIndex, first, heading, groups[block.BlockIndex], !heading && StructureRules.IsQualifier(piece)));
                    first = false;
                }
            }
        }

        return segments;
    }

    /// <summary>
    /// Keep-together groups (identified by their first block index, -1 for none): every row of a table that fits the
    /// target; and an introductory paragraph ending with ":" with the list or table it introduces (the whole list
    /// when it fits the target, otherwise at least its first item, so the introduction is never orphaned).
    /// </summary>
    private static int[] Groups(NormalizedContent content, ChunkingOptions options)
    {
        IReadOnlyList<NormalizedBlock> blocks = content.Blocks;
        int[] groups = Enumerable.Repeat(-1, blocks.Count).ToArray();
        int Size(int i) => TokenEstimator.Estimate(blocks[i].Text);

        for (int i = 0; i < blocks.Count;)
        {
            if (blocks[i].Type != ContentBlockType.TableRow || blocks[i].TableIndex is not { } table)
            {
                i++;
                continue;
            }

            int end = i;
            int tokens = 0;
            while (end < blocks.Count && blocks[end].Type == ContentBlockType.TableRow && blocks[end].TableIndex == table)
            {
                tokens += Size(end);
                end++;
            }

            if (tokens <= options.TargetTokens)
            {
                for (int k = i; k < end; k++)
                {
                    groups[k] = i;
                }
            }

            i = end;
        }

        for (int i = 0; i + 1 < blocks.Count; i++)
        {
            NormalizedBlock intro = blocks[i];
            NormalizedBlock next = blocks[i + 1];
            if (intro.Type is not (ContentBlockType.Paragraph or ContentBlockType.ListItem) || !StructureRules.IsIntroduction(intro.Text) ||
                next.Type is not (ContentBlockType.ListItem or ContentBlockType.TableRow) || groups[i] >= 0)
            {
                continue;
            }

            if (groups[i + 1] >= 0)
            {
                if (Size(i) + Enumerable.Range(i + 1, blocks.Count - i - 1).TakeWhile(k => groups[k] == groups[i + 1]).Sum(Size) <= options.TargetTokens)
                {
                    int table = groups[i + 1];
                    for (int k = i; k < blocks.Count && (k == i || groups[k] == table); k++)
                    {
                        groups[k] = i;
                    }
                }

                continue;
            }

            int last = i + 1;
            int total = Size(i) + Size(i + 1);
            while (last + 1 < blocks.Count && blocks[last + 1].Type == next.Type && groups[last + 1] < 0 &&
                   (next.Type != ContentBlockType.TableRow || blocks[last + 1].TableIndex == next.TableIndex))
            {
                total += Size(last + 1);
                last++;
            }

            int groupEnd = total <= options.TargetTokens ? last : i + 1;
            if (Size(i) + Size(i + 1) <= options.TargetTokens)
            {
                for (int k = i; k <= groupEnd; k++)
                {
                    groups[k] = i;
                }
            }
        }

        return groups;
    }

    /// <summary>Sentence ranges: a boundary follows . ! ? (also the Arabic question mark and the ellipsis) plus closing quotes/brackets and whitespace, or a line break.</summary>
    private static IEnumerable<(int Start, int End)> Sentences(string text)
    {
        int start = SkipSpace(text, 0);
        int i = start;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '\n')
            {
                int end = TrimEnd(text, start, i);
                if (end > start)
                {
                    yield return (start, end);
                }

                start = SkipSpace(text, i + 1);
                i = start;
                continue;
            }

            if (c is '.' or '!' or '?' or Chars.ArabicQuestionMark or Chars.Ellipsis)
            {
                int j = i + 1;
                while (j < text.Length && text[j] is '"' or '\'' or Chars.RightDoubleQuote or Chars.RightSingleQuote or ')' or ']')
                {
                    j++;
                }

                if (j < text.Length && char.IsWhiteSpace(text[j]) && text[j] != '\n')
                {
                    yield return (start, j);
                    start = SkipSpace(text, j);
                    i = start;
                    continue;
                }
            }

            i++;
        }

        int last = TrimEnd(text, start, text.Length);
        if (last > start)
        {
            yield return (start, last);
        }
    }

    /// <summary>Splits a range that exceeds the maximum at whitespace, then (for a single huge word) at text elements.</summary>
    private static IEnumerable<(int Start, int End)> Bounded(string text, int start, int end, int maximumTokens)
    {
        if (TokenEstimator.Estimate(text.AsSpan(start, end - start)) <= maximumTokens)
        {
            yield return (start, end);
            yield break;
        }

        int pieceStart = start;
        int pieceTokens = 0;
        int i = start;
        while (i < end)
        {
            int wordStart = i;
            while (i < end && !char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            int wordEnd = i;
            int wordTokens = TokenEstimator.Estimate(text.AsSpan(wordStart, wordEnd - wordStart));
            if (wordTokens > maximumTokens)
            {
                if (pieceTokens > 0)
                {
                    yield return (pieceStart, TrimEnd(text, pieceStart, wordStart));
                }

                foreach (var part in SplitWord(text, wordStart, wordEnd, maximumTokens))
                {
                    yield return part;
                }

                pieceTokens = 0;
                pieceStart = SkipSpace(text, wordEnd);
            }
            else if (pieceTokens + wordTokens > maximumTokens)
            {
                yield return (pieceStart, TrimEnd(text, pieceStart, wordStart));
                pieceStart = wordStart;
                pieceTokens = wordTokens;
            }
            else
            {
                pieceTokens += wordTokens;
            }

            while (i < end && char.IsWhiteSpace(text[i]))
            {
                i++;
            }
        }

        int last = TrimEnd(text, pieceStart, end);
        if (pieceTokens > 0 && last > pieceStart)
        {
            yield return (pieceStart, last);
        }
    }

    private static IEnumerable<(int Start, int End)> SplitWord(string text, int start, int end, int maximumTokens)
    {
        // No character estimates to more than one token, so a piece of at most `maximumTokens` characters fits.
        int budget = Math.Max(1, maximumTokens);
        int pieceStart = start;
        TextElementEnumerator elements = StringInfo.GetTextElementEnumerator(text[start..end]);
        while (elements.MoveNext())
        {
            int elementEnd = start + elements.ElementIndex + ((string)elements.Current).Length;
            if (elementEnd - pieceStart > budget && start + elements.ElementIndex > pieceStart)
            {
                yield return (pieceStart, start + elements.ElementIndex);
                pieceStart = start + elements.ElementIndex;
            }
        }

        if (end > pieceStart)
        {
            yield return (pieceStart, end);
        }
    }

    private static int SkipSpace(string text, int i)
    {
        while (i < text.Length && char.IsWhiteSpace(text[i]))
        {
            i++;
        }

        return i;
    }

    private static int TrimEnd(string text, int start, int end)
    {
        while (end > start && char.IsWhiteSpace(text[end - 1]))
        {
            end--;
        }

        return end;
    }
}
