using System.Text.RegularExpressions;
using SecurityPolicy.Application.Processing;

namespace SecurityPolicy.Application.Retrieval;

/// <summary>Weighted Reciprocal Rank Fusion: score = Σ weight / (k + rank) over the lists that contain the chunk.</summary>
public static class RankFusion
{
    public static double Score(int? semanticRank, int? lexicalRank, int? identifierRank, double semanticWeight, double lexicalWeight,
        double identifierWeight, int k)
    {
        double score = 0;
        if (semanticRank is { } s)
        {
            score += semanticWeight / (k + s);
        }

        if (lexicalRank is { } l)
        {
            score += lexicalWeight / (k + l);
        }

        if (identifierRank is { } i)
        {
            score += identifierWeight / (k + i);
        }

        return score;
    }

    /// <summary>Minimum identifier strength of a definitive match (own section, or an enhancement's definition in its control).</summary>
    public const double DefinitiveIdentifierStrength = 2.8;

    /// <summary>
    /// Final order: up to <paramref name="pinned"/> definitive identifier matches first (by fused score), then every other
    /// candidate by fused score × noise multiplier. Ties break on semantic rank, then chunk id (deterministic).
    /// </summary>
    public static List<RetrievalCandidate> Order(IEnumerable<RetrievalCandidate> candidates, int pinned)
    {
        List<RetrievalCandidate> sorted = candidates
            .OrderByDescending(c => c.FinalScore).ThenBy(c => c.SemanticRank ?? int.MaxValue).ThenBy(c => c.Chunk.Id)
            .ToList();
        List<RetrievalCandidate> first = sorted.Where(c => c.IdentifierStrength >= DefinitiveIdentifierStrength).Take(pinned).ToList();
        foreach (RetrievalCandidate candidate in first)
        {
            candidate.Pinned = true;
        }

        return [.. first, .. sorted.Except(first)];
    }
}

/// <summary>
/// Down-ranks (never removes) chunks that are rarely useful as evidence: contents pages, title/front matter and
/// reference lists. Questions that ask for publication details or contents keep them at full weight.
/// </summary>
public static partial class NoiseClassifier
{
    public static (double Multiplier, string? Reason) Classify(ChunkRecord chunk, bool questionAsksForFurniture, double multiplier)
    {
        if (questionAsksForFurniture)
        {
            return (1, null);
        }

        if (StructureRules.TableOfContentsShare(chunk.Text) >= 0.5)
        {
            return (multiplier, "Contents page");
        }

        if (chunk.Structure is { } structure &&
            structure.Sections.Where(s => !s.IsOverlapOnly).ToList() is { Count: > 0 } own && own.All(s => s.IsFrontMatter))
        {
            return (multiplier, "Front matter (title and publication details)");
        }

        if (chunk.HeadingPath.Length > 0 && ReferenceHeading().IsMatch(chunk.HeadingPath[^1]))
        {
            return (multiplier, "Reference list or index");
        }

        return (1, null);
    }

    [GeneratedRegex(@"^\s*(?:appendix\s+[a-z0-9]+\s*[:.\-–—]?\s*)?(references|bibliography|index|errata|acknowledg(e)?ments?|works cited)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReferenceHeading();
}

/// <summary>Section-continuity rules used to add neighbouring chunks without crossing document or section boundaries.</summary>
public static class Neighbours
{
    /// <summary>The chunk's last section continues in the next chunk (e.g. an exception after the rule).</summary>
    public static bool SectionContinuesAfter(ChunkRecord chunk) =>
        chunk.Structure is { Sections.Count: > 0 } s && s.Sections[^1].SectionEndBlockIndex > chunk.LastBlockIndex + 1 &&
        s.Sections[^1].HeadingBlockIndex is not null;

    /// <summary>The chunk starts inside a section whose heading (and opening requirement) is in an earlier chunk.</summary>
    public static bool StartsMidSection(ChunkRecord chunk) =>
        chunk.Structure is { } s && s.Sections.FirstOrDefault(x => !x.IsOverlapOnly) is { HeadingBlockIndex: { } heading } first &&
        heading < first.FirstBlockIndex && heading < chunk.FirstBlockIndex;

    /// <summary>Whether two chunks of the same result share a section (so the neighbour stays on topic).</summary>
    public static bool ShareSection(ChunkRecord a, ChunkRecord b)
    {
        if (a.ResultId != b.ResultId)
        {
            return false;
        }

        if (a.Structure is null || b.Structure is null)
        {
            return a.HeadingPath.SequenceEqual(b.HeadingPath);
        }

        var headings = a.Structure.Sections.Select(s => s.HeadingBlockIndex).ToHashSet();
        return b.Structure.Sections.Any(s => s.HeadingBlockIndex is not null && headings.Contains(s.HeadingBlockIndex));
    }
}
