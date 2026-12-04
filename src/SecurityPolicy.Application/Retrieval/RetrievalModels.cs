using SecurityPolicy.Application.Processing;
using SecurityPolicy.Domain.Processing;

namespace SecurityPolicy.Application.Retrieval;

/// <summary>One document the caller may read, at its current version and active processing result.</summary>
/// <param name="PublicationIdentifier">The publication's own identifier set by an administrator (e.g. "NIST SP 800-53 Rev. 5").</param>
/// <param name="AlternativeIdentifiers">Other names of the publication (abbreviations, revision spellings).</param>
public sealed record ScopeEntry(
    Guid DocumentId,
    string Title,
    string? CategoryName,
    Guid VersionId,
    int VersionNumber,
    Guid ResultId,
    int Generation,
    string? DeclaredIdentifier,
    string? DeclaredVersion,
    string? DetectedTitle,
    string ContentType,
    int ChunkCount,
    string? PublicationIdentifier = null,
    string[]? AlternativeIdentifiers = null);

/// <summary>
/// The authorized retrieval scope of one request: every search is restricted to <see cref="ResultIds"/>, which come
/// only from <see cref="Documents.DocumentAccessPolicy.FilterReadable"/>, the document's current version and that
/// version's active result. Superseded generations and older versions are never in scope.
/// </summary>
public sealed class RetrievalScope(IReadOnlyList<ScopeEntry> entries)
{
    private readonly Dictionary<Guid, ScopeEntry> byResult = entries.ToDictionary(e => e.ResultId);

    public IReadOnlyList<ScopeEntry> Entries { get; } = entries;
    public Guid[] ResultIds { get; } = entries.Select(e => e.ResultId).ToArray();
    public int ChunkCount => Entries.Sum(e => e.ChunkCount);

    public ScopeEntry? ForResult(Guid resultId) => byResult.GetValueOrDefault(resultId);

    public bool Contains(Guid resultId) => byResult.ContainsKey(resultId);
}

/// <summary>A search hit before fusion. Score meaning depends on the search (similarity, rank, match strength).</summary>
public sealed record ScoredChunk(Guid ChunkId, double Score, string? Detail = null);

public enum SemanticStrategy
{
    NotUsed,
    Exact,
    Approximate,
    ApproximateWithExactFallback
}

public sealed record SemanticSearchResult(IReadOnlyList<ScoredChunk> Hits, SemanticStrategy Strategy);

/// <summary>
/// Database search primitives (PostgreSQL full-text, regular expressions, pgvector). Every method receives the
/// authorized result ids and must not return chunks outside them.
/// </summary>
public interface ISearchIndex
{
    Task<int> CountEmbeddedAsync(Guid[] resultIds, string space, CancellationToken cancellationToken);

    Task<SemanticSearchResult> SemanticAsync(Guid[] resultIds, string space, float[] query, int limit, bool exact, int efSearch,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<ScoredChunk>> LexicalAsync(Guid[] resultIds, IReadOnlyList<string> terms, int limit, CancellationToken cancellationToken);

    Task<IReadOnlyList<ScoredChunk>> IdentifierAsync(Guid[] resultIds, QueryIdentifier identifier, int limit, CancellationToken cancellationToken);
}

/// <summary>Chunk fields needed for ranking, evidence and citations (loaded only for candidates).</summary>
public sealed record ChunkRecord(
    Guid Id,
    Guid ResultId,
    Guid DocumentId,
    Guid DocumentVersionId,
    int Generation,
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
    ChunkStructure? Structure,
    double? OcrConfidence = null)
{
    public string SourceReference =>
        CitationFormatter.SourceReference(StartPage, EndPage, SectionHeading, FirstParagraphIndex, LastParagraphIndex, Structure);

    /// <summary>Primary section path ("A > B > C") for display; null before the first heading.</summary>
    public string? SectionPath => HeadingPath.Length == 0 ? null : string.Join(" > ", HeadingPath);
}

public enum RetrievalMode
{
    Hybrid,
    LexicalOnly,
    SemanticOnly
}

/// <summary>
/// What to retrieve. <see cref="Question"/> is the (possibly rewritten, self-contained) question; the other members come
/// from query understanding and only steer ranking inside the caller's authorized scope — none of them can widen it.
/// </summary>
public sealed record RetrievalRequest(string Question)
{
    /// <summary>Extra formulations (other language, document vocabulary). Searched in addition to the question.</summary>
    public IReadOnlyList<string> AdditionalQueries { get; init; } = [];

    /// <summary>Documents the question names or clearly means (ignored unless they are in the authorized scope).</summary>
    public IReadOnlyCollection<Guid> FocusDocumentIds { get; init; } = [];

    /// <summary>Chunks cited by an earlier answer that the user asks to verify or explain (reloaded only if still in scope).</summary>
    public IReadOnlyCollection<Guid> CarriedChunkIds { get; init; } = [];

    /// <summary>The question asks about document metadata (owner, approval, dates, version, identifier).</summary>
    public bool AsksForMetadata { get; init; }

    /// <summary>A broad overview question: evidence is spread over documents (at most two passages per document, no neighbours).</summary>
    public bool Diverse { get; init; }
}

/// <summary>One fused candidate with every score that contributed (shown in administrator diagnostics).</summary>
public sealed class RetrievalCandidate(ChunkRecord chunk, ScopeEntry scope)
{
    public ChunkRecord Chunk { get; } = chunk;
    public ScopeEntry Scope { get; } = scope;
    public int? SemanticRank { get; set; }
    public double? SemanticSimilarity { get; set; }
    public int? LexicalRank { get; set; }
    public double? LexicalScore { get; set; }
    public int? IdentifierRank { get; set; }
    public string? IdentifierMatch { get; set; }

    /// <summary>Match strength from the identifier search (3 = own section, 2.8 = definition in parent control, ≤ 2 = weaker).</summary>
    public double? IdentifierStrength { get; set; }

    /// <summary>Placed first because it is the definitive section of an identifier named in the question.</summary>
    public bool Pinned { get; set; }

    /// <summary>The identifier (e.g. "AC-2(3)") this chunk definitively matches, when pinned.</summary>
    public string? PinnedIdentifier { get; set; }

    /// <summary>Cited by the answer the user asks to verify or explain.</summary>
    public bool Carried { get; set; }

    /// <summary>Belongs to a document the question names.</summary>
    public bool Focused { get; set; }

    /// <summary>Number of search queries (question + additional formulations) whose results contained this chunk.</summary>
    public int QueryHits { get; set; }

    public double FusedScore { get; set; }
    public double NoiseMultiplier { get; set; } = 1;
    public string? NoiseReason { get; set; }
    public double FocusMultiplier { get; set; } = 1;
    public double FinalScore => FusedScore * NoiseMultiplier * FocusMultiplier;
    public int FinalRank { get; set; }
    public bool Selected { get; set; }
    public string? SelectionReason { get; set; }
}

/// <summary>Evidence passed to answer generation, with its application-generated label (S1, S2, …).</summary>
/// <param name="MatchedIdentifier">Identifier from the question that this chunk defines (server-derived, not model output).</param>
/// <param name="Carried">Cited by the earlier answer being verified or explained.</param>
/// <param name="ExternalSource">The document is recognized as an external publication (standard, framework or guidance).</param>
public sealed record EvidenceItem(string Label, ChunkRecord Chunk, ScopeEntry Scope, bool IsNeighbour, int EstimatedTokens,
    string? MatchedIdentifier = null, bool Carried = false, bool ExternalSource = false);

public sealed record RetrievalTimings(double Embedding, double Semantic, double Lexical, double Identifier, double Total);

public sealed record RetrievalOutcome(
    QueryAnalysis Analysis,
    RetrievalScope Scope,
    IReadOnlyList<RetrievalCandidate> Candidates,
    IReadOnlyList<EvidenceItem> Evidence,
    bool SemanticUsed,
    SemanticStrategy SemanticStrategy,
    string? SemanticUnavailableReason,
    int EmbeddedAuthorizedChunks,
    string EmbeddingSpace,
    RetrievalTimings Timings)
{
    /// <summary>Documents the ranking was focused on (named in the question), within the authorized scope.</summary>
    public IReadOnlyCollection<Guid> FocusDocuments { get; init; } = [];

    /// <summary>All queries that were searched (the question first).</summary>
    public IReadOnlyList<string> Queries { get; init; } = [];
}
