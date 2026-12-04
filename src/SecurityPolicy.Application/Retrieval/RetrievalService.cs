using System.Diagnostics;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Ai;
using SecurityPolicy.Application.Documents;
using SecurityPolicy.Domain.Documents;

namespace SecurityPolicy.Application.Retrieval;

public interface IRetrievalScopeResolver
{
    Task<RetrievalScope> ResolveAsync(AccessSubject subject, CancellationToken cancellationToken);
}

/// <summary>
/// Builds the authorized scope from the single access policy. Archived documents are excluded for everyone
/// (including administrators) because they are not current policy.
/// </summary>
internal sealed class RetrievalScopeResolver(IApplicationDbContext db) : IRetrievalScopeResolver
{
    public async Task<RetrievalScope> ResolveAsync(AccessSubject subject, CancellationToken cancellationToken)
    {
        IQueryable<Document> readable = DocumentAccessPolicy.FilterReadable(db.Documents.AsNoTracking(), subject)
            .Where(d => d.Status == DocumentStatus.Active);
        List<ScopeEntry> entries = await (
            from d in readable
            join v in db.DocumentVersions.AsNoTracking() on d.CurrentVersionId equals v.Id
            join r in db.ProcessingResults.AsNoTracking() on v.Id equals r.DocumentVersionId
            where r.IsActive && r.ChunkCount > 0
            select new ScopeEntry(d.Id, d.Title, d.Category!.Name, v.Id, v.VersionNumber, r.Id, r.Generation, r.DeclaredIdentifier,
                r.DeclaredVersion, r.DetectedTitle, v.ContentType, r.ChunkCount, d.PublicationIdentifier, d.AlternativeIdentifiers)).ToListAsync(cancellationToken);
        return new RetrievalScope(entries);
    }
}

public interface IRetrievalService
{
    Task<RetrievalOutcome> RetrieveAsync(string question, AccessSubject subject, RetrievalMode mode, CancellationToken cancellationToken);

    Task<RetrievalOutcome> RetrieveAsync(RetrievalRequest request, AccessSubject subject, RetrievalMode mode, CancellationToken cancellationToken);

    /// <summary>Loads chunks by id, restricted to the given scope (used again when citations are resolved).</summary>
    Task<IReadOnlyList<ChunkRecord>> LoadChunksAsync(IReadOnlyCollection<Guid> chunkIds, RetrievalScope scope, CancellationToken cancellationToken);
}

/// <summary>
/// Hybrid retrieval: semantic (pgvector), lexical (PostgreSQL full-text) and exact identifier search over the
/// authorized scope, fused with weighted RRF across the question and its additional formulations, noise down-ranking,
/// document focus, de-duplication, section-aware neighbour expansion and a token-budgeted evidence selection.
/// No AI provider is called except to embed the queries. Every search receives only the authorized result ids.
/// </summary>
internal sealed class RetrievalService(
    IApplicationDbContext db,
    IRetrievalScopeResolver scopes,
    ISearchIndex index,
    IEmbeddingProvider embeddings,
    IOptions<AiOptions> options,
    ILogger<RetrievalService> logger) : IRetrievalService
{
    public const int MaximumAdditionalQueries = 3;
    private const int FocusCandidates = 12;

    public Task<RetrievalOutcome> RetrieveAsync(string question, AccessSubject subject, RetrievalMode mode, CancellationToken cancellationToken) =>
        RetrieveAsync(new RetrievalRequest(question), subject, mode, cancellationToken);

    public async Task<RetrievalOutcome> RetrieveAsync(RetrievalRequest request, AccessSubject subject, RetrievalMode mode, CancellationToken cancellationToken)
    {
        RetrievalOptions settings = options.Value.Retrieval;
        string space = embeddings.Model.Space;
        var total = Stopwatch.StartNew();
        QueryAnalysis analysis = QueryAnalyzer.Analyze(request.Question);
        List<string> queries = Queries(request);
        List<QueryIdentifier> identifiers = Identifiers(analysis, queries);
        bool asksForFurniture = analysis.AsksForDocumentFurniture || request.AsksForMetadata;
        RetrievalScope scope = await scopes.ResolveAsync(subject, cancellationToken);
        if (scope.ResultIds.Length == 0)
        {
            return new RetrievalOutcome(analysis, scope, [], [], false, SemanticStrategy.NotUsed, "No documents are available to you.", 0, space,
                new RetrievalTimings(0, 0, 0, 0, total.Elapsed.TotalMilliseconds))
            { Queries = queries };
        }

        // Focus: documents named in the question (deterministic) or understood from the conversation — scope-restricted.
        HashSet<Guid> focus = DocumentReferences.Detect(request.Question, scope)
            .Concat(request.FocusDocumentIds.Where(id => scope.Entries.Any(e => e.DocumentId == id))).ToHashSet();
        Guid[] focusResults = scope.Entries.Where(e => focus.Contains(e.DocumentId)).Select(e => e.ResultId).ToArray();
        bool narrowFocus = focusResults.Length > 0 && focusResults.Length < scope.ResultIds.Length;
        if (focus.Count > 0)
        {
            // An extra formulation that only names a focused document ("The NIST Cybersecurity Framework (CSF) 2.0") matches
            // every chunk of it equally and displaces the chunks that answer the question; the focus already covers it.
            List<ScopeEntry> focused = [.. scope.Entries.Where(e => focus.Contains(e.DocumentId))];
            queries = WithoutNameOnlyQueries(queries, focused);
            // Inside the focused documents their names are shared by every chunk: searching for them only dilutes the
            // words that matter ("What are the Functions of The NIST Cybersecurity Framework (CSF) 2.0?" → "What are the
            // Functions?"). The focus itself keeps the search on those documents.
            string original = queries[0];
            queries = [.. queries.Select(q => WithoutFocusedNames(q, focused)).Distinct(StringComparer.OrdinalIgnoreCase)];
            if (!string.Equals(queries[0], original, StringComparison.OrdinalIgnoreCase))
            {
                // The original wording stays as an additional (lower-weighted) formulation: it keeps the topic of the
                // named document, so words such as "functions" do not drift to other documents.
                queries.Insert(1, original);
            }
            analysis = QueryAnalyzer.Analyze(queries[0]);
            identifiers = Identifiers(analysis, queries);
        }

        // ---- semantic ----
        double embeddingMs = 0, semanticMs = 0;
        int embedded = 0;
        string? semanticUnavailable = null;
        SemanticStrategy strategy = SemanticStrategy.NotUsed;
        var semanticLists = new List<IReadOnlyList<ScoredChunk>>();
        IReadOnlyList<ScoredChunk> focusSemantic = [];
        if (mode != RetrievalMode.LexicalOnly)
        {
            var watch = Stopwatch.StartNew();
            embedded = await index.CountEmbeddedAsync(scope.ResultIds, space, cancellationToken);
            if (embedded == 0)
            {
                semanticUnavailable = "No authorized document has been indexed for semantic search yet.";
            }
            else
            {
                try
                {
                    EmbeddingBatch vectors = await embeddings.EmbedAsync(queries, EmbeddingPurpose.Query, cancellationToken);
                    embeddingMs = vectors.Duration.TotalMilliseconds;
                    watch.Restart();
                    bool exact = embedded <= settings.ExactSearchMaximumChunks;
                    foreach (float[] vector in vectors.Vectors)
                    {
                        SemanticSearchResult semantic = await index.SemanticAsync(scope.ResultIds, space, vector, settings.SemanticCandidates, exact,
                            settings.HnswEfSearch, cancellationToken);
                        semanticLists.Add(semantic.Hits);
                        strategy = semantic.Strategy;
                    }

                    if (narrowFocus)
                    {
                        focusSemantic = (await index.SemanticAsync(focusResults, space, vectors.Vectors[0], FocusCandidates, exact: true,
                            settings.HnswEfSearch, cancellationToken)).Hits;
                    }

                    semanticMs = watch.Elapsed.TotalMilliseconds;
                }
                catch (AiProviderException exception)
                {
                    semanticUnavailable = "Semantic search is temporarily unavailable; keyword and identifier search were used.";
                    logger.LogWarning("Query embedding failed ({FailureKind}); continuing without semantic search.", exception.Kind);
                }
            }
        }

        // ---- lexical and identifiers ----
        double lexicalMs = 0, identifierMs = 0;
        var lexicalLists = new List<IReadOnlyList<ScoredChunk>>();
        IReadOnlyList<ScoredChunk> focusLexical = [];
        var identifierHits = new List<(ScoredChunk Hit, string Identifier)>();
        if (mode != RetrievalMode.SemanticOnly)
        {
            var watch = Stopwatch.StartNew();
            foreach (string query in queries)
            {
                IReadOnlyList<string> terms = query == request.Question ? analysis.SearchTerms : QueryAnalyzer.SearchTerms(QueryAnalyzer.Normalize(query));
                lexicalLists.Add(terms.Count == 0 ? [] : await index.LexicalAsync(scope.ResultIds, terms, settings.LexicalCandidates, cancellationToken));
            }

            if (narrowFocus && analysis.SearchTerms.Count > 0)
            {
                focusLexical = await index.LexicalAsync(focusResults, analysis.SearchTerms, FocusCandidates, cancellationToken);
            }

            lexicalMs = watch.Elapsed.TotalMilliseconds;
            watch.Restart();
            foreach (QueryIdentifier identifier in identifiers)
            {
                foreach (ScoredChunk hit in await index.IdentifierAsync(scope.ResultIds, identifier, settings.IdentifierCandidates, cancellationToken))
                {
                    identifierHits.Add((hit with { Detail = $"{identifier.Display} ({hit.Detail})" }, identifier.Display));
                }
            }

            // Strongest matches first across identifiers (heading matches score higher than text mentions).
            identifierHits = identifierHits.OrderByDescending(h => h.Hit.Score).DistinctBy(h => h.Hit.ChunkId).Take(settings.IdentifierCandidates).ToList();
            identifierMs = watch.Elapsed.TotalMilliseconds;
        }

        // ---- candidates ----
        List<ChunkRecord> carried = request.CarriedChunkIds.Count == 0 || settings.MaximumCarriedEvidence == 0
            ? []
            : (await LoadChunksAsync(request.CarriedChunkIds.Take(settings.MaximumCarriedEvidence).ToList(), scope, cancellationToken)).ToList();
        var ids = semanticLists.SelectMany(l => l).Concat(lexicalLists.SelectMany(l => l)).Concat(focusSemantic).Concat(focusLexical)
            .Select(h => h.ChunkId).Concat(identifierHits.Select(h => h.Hit.ChunkId)).ToHashSet();
        ids.ExceptWith(carried.Select(c => c.Id));
        Dictionary<Guid, ChunkRecord> chunks = (await LoadChunksAsync(ids, scope, cancellationToken)).Concat(carried).ToDictionary(c => c.Id);
        var candidates = new Dictionary<Guid, RetrievalCandidate>();
        RetrievalCandidate? Candidate(Guid id)
        {
            if (candidates.TryGetValue(id, out RetrievalCandidate? existing))
            {
                return existing;
            }

            if (!chunks.TryGetValue(id, out ChunkRecord? chunk) || scope.ForResult(chunk.ResultId) is not { } entry)
            {
                return null; // defensive: never rank anything outside the authorized scope
            }

            return candidates[id] = new RetrievalCandidate(chunk, entry) { Focused = focus.Contains(entry.DocumentId) };
        }

        var scores = new Dictionary<Guid, double>();
        void Add(Guid id, double value) => scores[id] = scores.GetValueOrDefault(id) + value;
        for (int q = 0; q < queries.Count; q++)
        {
            double weight = q == 0 ? 1 : settings.AdditionalQueryWeight;
            var hitInQuery = new HashSet<Guid>();
            IReadOnlyList<ScoredChunk> semanticHits = q < semanticLists.Count ? semanticLists[q] : [];
            for (int i = 0; i < semanticHits.Count; i++)
            {
                if (Candidate(semanticHits[i].ChunkId) is { } c)
                {
                    c.SemanticRank = Math.Min(c.SemanticRank ?? int.MaxValue, i + 1);
                    c.SemanticSimilarity = Math.Max(c.SemanticSimilarity ?? double.MinValue, semanticHits[i].Score);
                    Add(c.Chunk.Id, weight * settings.SemanticWeight / (settings.FusionK + i + 1));
                    hitInQuery.Add(c.Chunk.Id);
                }
            }

            IReadOnlyList<ScoredChunk> lexicalHits = q < lexicalLists.Count ? lexicalLists[q] : [];
            for (int i = 0; i < lexicalHits.Count; i++)
            {
                if (Candidate(lexicalHits[i].ChunkId) is { } c)
                {
                    c.LexicalRank = Math.Min(c.LexicalRank ?? int.MaxValue, i + 1);
                    c.LexicalScore = Math.Max(c.LexicalScore ?? double.MinValue, lexicalHits[i].Score);
                    Add(c.Chunk.Id, weight * settings.LexicalWeight / (settings.FusionK + i + 1));
                    hitInQuery.Add(c.Chunk.Id);
                }
            }

            foreach (Guid id in hitInQuery)
            {
                candidates[id].QueryHits++;
            }
        }

        // Ranks inside the named documents: a focused chunk gets at least the contribution of its in-document rank.
        foreach ((IReadOnlyList<ScoredChunk> list, double weight) in new[] { (focusSemantic, settings.SemanticWeight), (focusLexical, settings.LexicalWeight) })
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (Candidate(list[i].ChunkId) is { } c)
                {
                    Add(c.Chunk.Id, weight / (settings.FusionK + i + 1) * 0.5);
                }
            }
        }

        var pinnedIdentifiers = new Dictionary<Guid, string>();
        for (int i = 0; i < identifierHits.Count; i++)
        {
            if (Candidate(identifierHits[i].Hit.ChunkId) is { } c)
            {
                c.IdentifierRank = i + 1;
                c.IdentifierMatch = identifierHits[i].Hit.Detail;
                c.IdentifierStrength = identifierHits[i].Hit.Score;
                pinnedIdentifiers[c.Chunk.Id] = identifierHits[i].Identifier;
                Add(c.Chunk.Id, settings.IdentifierWeight / (settings.FusionK + i + 1));
            }
        }

        foreach (ChunkRecord chunk in carried)
        {
            if (Candidate(chunk.Id) is { } c)
            {
                c.Carried = true;
            }
        }

        foreach (RetrievalCandidate c in candidates.Values)
        {
            c.FusedScore = scores.GetValueOrDefault(c.Chunk.Id);
            (c.NoiseMultiplier, c.NoiseReason) = NoiseClassifier.Classify(c.Chunk, asksForFurniture, settings.NoiseMultiplier);
            c.FocusMultiplier = c.Focused && narrowFocus ? settings.FocusBoost : 1;
        }

        List<RetrievalCandidate> ranked = RankFusion.Order(candidates.Values, settings.PinnedIdentifierMatches);
        foreach (RetrievalCandidate pinned in ranked.Where(c => c.Pinned))
        {
            pinned.PinnedIdentifier = pinnedIdentifiers.GetValueOrDefault(pinned.Chunk.Id);
        }

        // What the user asks to verify or explain comes first; it was re-authorized when it was loaded.
        ranked = [.. ranked.Where(c => c.Carried), .. ranked.Where(c => !c.Carried)];
        if (asksForFurniture && narrowFocus)
        {
            // Metadata questions about a named document: its opening chunk (title block, identifier, version) is evidence.
            var headers = new List<RetrievalCandidate>();
            foreach (Guid resultId in focusResults.Take(3))
            {
                if (await LoadByIndexAsync(resultId, 0, scope, cancellationToken) is { } header && scope.ForResult(resultId) is { } entry)
                {
                    RetrievalCandidate candidate = candidates.GetValueOrDefault(header.Id) ?? new RetrievalCandidate(header, entry) { Focused = true };
                    candidate.SelectionReason = "Opening of a document named in the question";
                    headers.Add(candidate);
                }
            }

            int insertAt = ranked.TakeWhile(c => c.Carried || c.Pinned).Count();
            ranked = [.. ranked.Take(insertAt), .. headers, .. ranked.Skip(insertAt).Where(c => headers.All(h => h.Chunk.Id != c.Chunk.Id))];
        }

        for (int i = 0; i < ranked.Count; i++)
        {
            ranked[i].FinalRank = i + 1;
        }

        IReadOnlyList<EvidenceItem> evidence = await SelectEvidenceAsync(ranked, scope, settings, narrowFocus, request.Diverse, cancellationToken);
        total.Stop();
        return new RetrievalOutcome(analysis, scope, ranked, evidence, semanticLists.Any(l => l.Count > 0), strategy, semanticUnavailable, embedded, space,
            new RetrievalTimings(embeddingMs, semanticMs, lexicalMs, identifierMs, total.Elapsed.TotalMilliseconds))
        {
            FocusDocuments = focus,
            Queries = queries
        };
    }

    /// <summary>
    /// Removes additional queries (never the question itself) whose words all belong to the name of a focused document:
    /// its title, detected title, publication identifier or alternative identifiers.
    /// </summary>
    public static List<string> WithoutNameOnlyQueries(List<string> queries, IEnumerable<ScopeEntry> focused)
    {
        HashSet<string> nameWords = focused
            .SelectMany(e => new[] { e.Title, e.DetectedTitle, e.PublicationIdentifier }.Concat(e.AlternativeIdentifiers ?? []))
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .SelectMany(n => DocumentReferences.Normalize(n!).Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .ToHashSet(StringComparer.Ordinal);
        nameWords.UnionWith(["the", "of", "and", "a", "an", "document", "publication"]);
        return [queries[0], .. queries.Skip(1).Where(q =>
            !DocumentReferences.Normalize(q).Split(' ', StringSplitOptions.RemoveEmptyEntries).All(nameWords.Contains))];
    }

    /// <summary>
    /// Removes the titles and publication identifiers of the focused documents from a query; keeps the query unchanged
    /// when fewer than two content words would remain.
    /// </summary>
    public static string WithoutFocusedNames(string query, IReadOnlyList<ScopeEntry> focused)
    {
        // Titles first (an identifier can be part of a title, e.g. "(CSF) 2.0"), then the identifiers.
        string stripped = query;
        foreach (ScopeEntry entry in focused)
        {
            stripped = DocumentReferences.RemoveTitle(stripped, entry);
            if (!string.IsNullOrWhiteSpace(entry.DetectedTitle) && entry.DetectedTitle != entry.Title)
            {
                stripped = DocumentReferences.RemoveTitle(stripped, entry with { Title = entry.DetectedTitle });
            }
        }

        stripped = QueryAnalyzer.Normalize(PublicationIdentifiers.RemoveMentions(stripped, focused, string.Empty));
        int contentWords = QueryAnalyzer.Analyze(stripped).SearchTerms.Count;
        return contentWords >= 2 || (contentWords == 1 && QueryAnalyzer.Analyze(query).SearchTerms.Count <= 2) ? stripped : query;
    }

    /// <summary>The question first, then distinct additional formulations (bounded in number and length).</summary>
    public static List<string> Queries(RetrievalRequest request)
    {
        var queries = new List<string> { request.Question };
        foreach (string raw in request.AdditionalQueries)
        {
            string query = QueryAnalyzer.Normalize(raw);
            if (query.Length is 0 or > 300 || queries.Any(q => string.Equals(QueryAnalyzer.Normalize(q), query, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            queries.Add(query);
            if (queries.Count > MaximumAdditionalQueries)
            {
                break;
            }
        }

        return queries;
    }

    private static List<QueryIdentifier> Identifiers(QueryAnalysis analysis, List<string> queries)
    {
        var identifiers = analysis.Identifiers.ToList();
        foreach (string query in queries.Skip(1))
        {
            foreach (QueryIdentifier identifier in QueryAnalyzer.Analyze(query).Identifiers)
            {
                if (identifiers.Count < 8 && identifiers.All(i => i.Display != identifier.Display))
                {
                    identifiers.Add(identifier);
                }
            }
        }

        return identifiers;
    }

    private async Task<IReadOnlyList<EvidenceItem>> SelectEvidenceAsync(List<RetrievalCandidate> ranked, RetrievalScope scope,
        RetrievalOptions settings, bool narrowFocus, bool diverse, CancellationToken cancellationToken)
    {
        const int PerDocumentWhenDiverse = 2;
        var anchors = new List<RetrievalCandidate>();
        var perDocument = new Dictionary<Guid, int>();
        var seenHashes = new HashSet<string>(StringComparer.Ordinal);
        int budget = settings.ContextTokenBudget;
        int used = 0, unfocused = 0, supporting = 0, carried = 0;
        bool hasPinned = ranked.Any(c => c.Pinned);
        foreach (RetrievalCandidate candidate in ranked)
        {
            if (anchors.Count >= settings.MaximumEvidence)
            {
                break;
            }

            if (!seenHashes.Add(candidate.Chunk.ContentHash))
            {
                candidate.SelectionReason = "Duplicate of a higher-ranked chunk with identical text";
                continue;
            }

            if (candidate.Carried && ++carried > settings.MaximumCarriedEvidence)
            {
                candidate.SelectionReason = "Carried evidence limit reached";
                continue;
            }

            bool special = candidate.Carried || candidate.Pinned || candidate.SelectionReason is not null;
            if (!special && narrowFocus && !candidate.Focused && unfocused >= settings.MaximumUnfocusedEvidence)
            {
                candidate.SelectionReason = "Not from a document named in the question (limit reached)";
                continue;
            }

            if (!special && hasPinned && supporting >= settings.MaximumSupportingEvidence)
            {
                candidate.SelectionReason = "Supporting evidence limit reached (the identifier's own section is included)";
                continue;
            }

            if (!special && diverse && perDocument.GetValueOrDefault(candidate.Scope.DocumentId) >= PerDocumentWhenDiverse)
            {
                candidate.SelectionReason = "Broad question: other documents get room in the evidence";
                continue;
            }

            int tokens = candidate.Chunk.EstimatedTokenCount;
            if (used + tokens > budget)
            {
                candidate.SelectionReason = "Context budget reached";
                continue;
            }

            used += tokens;
            candidate.Selected = true;
            candidate.SelectionReason ??= candidate.Carried ? "Cited in the answer being checked"
                : candidate.Pinned ? "Definitive match for an identifier in the question"
                : "Top ranked";
            if (!special)
            {
                supporting++;
                if (narrowFocus && !candidate.Focused)
                {
                    unfocused++;
                }
            }

            perDocument[candidate.Scope.DocumentId] = perDocument.GetValueOrDefault(candidate.Scope.DocumentId) + 1;
            anchors.Add(candidate);
        }

        // Neighbour expansion: keep a requirement with the rest of its section (exceptions, conditions, the heading).
        var selectedIds = anchors.Select(a => a.Chunk.Id).ToHashSet();
        var neighbours = new Dictionary<Guid, List<(ChunkRecord Chunk, bool Before)>>();
        if (settings.ExpandNeighbours && !diverse)
        {
            foreach (RetrievalCandidate anchor in anchors.Take(settings.NeighbourExpansionTopResults))
            {
                var wanted = new List<(int Index, bool Before)>();
                if (Neighbours.StartsMidSection(anchor.Chunk))
                {
                    wanted.Add((anchor.Chunk.ChunkIndex - 1, true));
                }

                if (Neighbours.SectionContinuesAfter(anchor.Chunk))
                {
                    wanted.Add((anchor.Chunk.ChunkIndex + 1, false));
                }

                foreach ((int chunkIndex, bool before) in wanted)
                {
                    ChunkRecord? neighbour = await LoadByIndexAsync(anchor.Chunk.ResultId, chunkIndex, scope, cancellationToken);
                    if (neighbour is null || selectedIds.Contains(neighbour.Id) || !Neighbours.ShareSection(anchor.Chunk, neighbour) ||
                        used + neighbour.EstimatedTokenCount > budget || !seenHashes.Add(neighbour.ContentHash))
                    {
                        continue;
                    }

                    used += neighbour.EstimatedTokenCount;
                    selectedIds.Add(neighbour.Id);
                    if (!neighbours.TryGetValue(anchor.Chunk.Id, out var list))
                    {
                        neighbours[anchor.Chunk.Id] = list = [];
                    }

                    list.Add((neighbour, before));
                }
            }
        }

        HashSet<Guid> external = await ExternalResultsAsync(anchors.Select(a => a.Scope).DistinctBy(s => s.ResultId).ToList(), cancellationToken);
        var evidence = new List<EvidenceItem>();
        int label = 0;
        string Next() => "S" + (++label).ToString(CultureInfo.InvariantCulture);
        foreach (RetrievalCandidate anchor in anchors)
        {
            bool isExternal = external.Contains(anchor.Chunk.ResultId);
            List<(ChunkRecord Chunk, bool Before)> around = neighbours.GetValueOrDefault(anchor.Chunk.Id) ?? [];
            foreach ((ChunkRecord chunk, _) in around.Where(n => n.Before))
            {
                evidence.Add(new EvidenceItem(Next(), chunk, anchor.Scope, true, chunk.EstimatedTokenCount, ExternalSource: isExternal));
            }

            evidence.Add(new EvidenceItem(Next(), anchor.Chunk, anchor.Scope, false, anchor.Chunk.EstimatedTokenCount,
                anchor.Pinned ? anchor.PinnedIdentifier : null, anchor.Carried, isExternal));
            foreach ((ChunkRecord chunk, _) in around.Where(n => !n.Before))
            {
                evidence.Add(new EvidenceItem(Next(), chunk, anchor.Scope, true, chunk.EstimatedTokenCount, ExternalSource: isExternal));
            }
        }

        return evidence;
    }

    /// <summary>Results whose document is an external framework (by metadata or by the opening text of the document).</summary>
    private async Task<HashSet<Guid>> ExternalResultsAsync(List<ScopeEntry> entries, CancellationToken cancellationToken)
    {
        var external = entries.Where(e => SourceKinds.IsExternalFramework(e, null)).Select(e => e.ResultId).ToHashSet();
        Guid[] unknown = entries.Where(e => !external.Contains(e.ResultId)).Select(e => e.ResultId).ToArray();
        if (unknown.Length == 0)
        {
            return external;
        }

        var openings = await db.DocumentChunks.AsNoTracking().Where(c => unknown.Contains(c.ResultId) && c.ChunkIndex <= 1)
            .Select(c => new { c.ResultId, c.Text }).ToListAsync(cancellationToken);
        foreach (var group in openings.GroupBy(o => o.ResultId))
        {
            ScopeEntry entry = entries.First(e => e.ResultId == group.Key);
            if (SourceKinds.IsExternalFramework(entry, string.Join("\n", group.Select(g => g.Text))))
            {
                external.Add(group.Key);
            }
        }

        return external;
    }

    public async Task<IReadOnlyList<ChunkRecord>> LoadChunksAsync(IReadOnlyCollection<Guid> chunkIds, RetrievalScope scope, CancellationToken cancellationToken)
    {
        if (chunkIds.Count == 0 || scope.ResultIds.Length == 0)
        {
            return [];
        }

        Guid[] ids = chunkIds.ToArray();
        Guid[] results = scope.ResultIds;
        return await db.DocumentChunks.AsNoTracking()
            .Where(c => ids.Contains(c.Id) && results.Contains(c.ResultId))
            .Select(c => new ChunkRecord(c.Id, c.ResultId, c.DocumentId, c.DocumentVersionId, c.Generation, c.ChunkIndex, c.Text,
                c.EstimatedTokenCount, c.SectionHeading, c.HeadingPath, c.StartPage, c.EndPage, c.FirstBlockIndex, c.LastBlockIndex,
                c.FirstParagraphIndex, c.LastParagraphIndex, c.StartOffset, c.EndOffset, c.ContentHash, c.Structure, c.OcrConfidence))
            .ToListAsync(cancellationToken);
    }

    private async Task<ChunkRecord?> LoadByIndexAsync(Guid resultId, int chunkIndex, RetrievalScope scope, CancellationToken cancellationToken)
    {
        if (chunkIndex < 0 || !scope.Contains(resultId))
        {
            return null;
        }

        return await db.DocumentChunks.AsNoTracking()
            .Where(c => c.ResultId == resultId && c.ChunkIndex == chunkIndex)
            .Select(c => new ChunkRecord(c.Id, c.ResultId, c.DocumentId, c.DocumentVersionId, c.Generation, c.ChunkIndex, c.Text,
                c.EstimatedTokenCount, c.SectionHeading, c.HeadingPath, c.StartPage, c.EndPage, c.FirstBlockIndex, c.LastBlockIndex,
                c.FirstParagraphIndex, c.LastParagraphIndex, c.StartOffset, c.EndOffset, c.ContentHash, c.Structure, c.OcrConfidence))
            .SingleOrDefaultAsync(cancellationToken);
    }
}
