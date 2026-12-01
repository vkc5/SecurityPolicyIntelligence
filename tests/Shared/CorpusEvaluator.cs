using System.Security.Cryptography;
using System.Text;
using SecurityPolicy.Application.Processing;
using SecurityPolicy.Domain.Processing;

namespace SecurityPolicy.Tests.Shared;

/// <summary>Measured quality of one processed document against its ground truth.</summary>
public sealed record EvaluationResult(
    int Sentences,
    int Found,
    int Duplicated,
    int CitedCorrectly,
    int Chunks,
    int ChunkInvariantViolations,
    int UncoveredCharacters,
    IReadOnlyList<string> Missing,
    IReadOnlyList<string> Miscited)
{
    public double Recall => Sentences == 0 ? 1 : Found / (double)Sentences;

    /// <summary>Share of found sentences whose chunk cites the expected section at that exact position.</summary>
    public double CitationAccuracy => Found == 0 ? 1 : CitedCorrectly / (double)Found;
}

/// <summary>
/// Measures content loss and citation correctness. A sentence is found when it occurs verbatim in the normalized text
/// (line breaks read as spaces). It is cited correctly when the chunk whose own content contains it lists, at that
/// offset, a section whose heading equals (or ends with) the expected section heading. Chunk invariants (exact text at
/// offsets, SHA-256, size limit, coverage of every non-whitespace character) are re-checked.
/// </summary>
public static class CorpusEvaluator
{
    public static EvaluationResult Evaluate(NormalizedContent content, IReadOnlyList<ChunkDraft> chunks, ChunkingOptions options,
        IReadOnlyList<(string Sentence, string Section)> truth)
    {
        // Whitespace runs (line and block breaks, e.g. a sentence continued on the next page) read as one space; map
        // keeps every flat position's offset in the normalized text.
        var builder = new StringBuilder(content.Text.Length);
        var map = new List<int>(content.Text.Length);
        for (int i = 0; i < content.Text.Length; i++)
        {
            bool space = char.IsWhiteSpace(content.Text[i]);
            if (space && builder.Length > 0 && builder[^1] == ' ')
            {
                continue;
            }

            builder.Append(space ? ' ' : content.Text[i]);
            map.Add(i);
        }

        string flat = builder.ToString();
        int found = 0, duplicated = 0, cited = 0;
        var missing = new List<string>();
        var miscited = new List<string>();
        foreach (var (sentence, section) in truth)
        {
            int index = flat.IndexOf(sentence, StringComparison.Ordinal);
            if (index < 0)
            {
                missing.Add(sentence);
                continue;
            }

            found++;
            if (flat.IndexOf(sentence, index + 1, StringComparison.Ordinal) >= 0)
            {
                duplicated++;
            }

            int position = map[index];

            ChunkDraft? chunk = chunks.FirstOrDefault(c => c.Structure.ContentStartOffset <= position && position < c.EndOffset);
            ChunkSection? span = chunk?.Structure.Sections.FirstOrDefault(s => !s.IsOverlapOnly && s.StartOffset <= position && position < s.EndOffset);
            if (span?.Heading is { } heading && (heading == section || heading.EndsWith(" " + section, StringComparison.Ordinal) ||
                                                 section.EndsWith(" " + heading, StringComparison.Ordinal)))
            {
                cited++;
            }
            else
            {
                miscited.Add($"{sentence} → {span?.Heading ?? "(none)"} (expected {section})");
            }
        }

        int violations = 0;
        var covered = new bool[content.Text.Length];
        foreach (ChunkDraft chunk in chunks)
        {
            bool ok = content.Text[chunk.StartOffset..chunk.EndOffset] == chunk.Text &&
                      Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(chunk.Text))) == chunk.ContentHash &&
                      chunk.EstimatedTokenCount <= options.MaximumTokens && chunk.Structure.Sections.Count > 0 &&
                      chunk.Structure.Sections[0].StartOffset == chunk.StartOffset && chunk.Structure.Sections[^1].EndOffset == chunk.EndOffset;
            violations += ok ? 0 : 1;
            for (int i = chunk.StartOffset; i < chunk.EndOffset; i++)
            {
                covered[i] = true;
            }
        }

        int uncovered = Enumerable.Range(0, content.Text.Length).Count(i => !covered[i] && !char.IsWhiteSpace(content.Text[i]));
        return new EvaluationResult(truth.Count, found, duplicated, cited, chunks.Count, violations, uncovered, missing, miscited);
    }
}
