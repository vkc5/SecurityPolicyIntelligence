using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Ai;
using SecurityPolicy.Application.Common;
using SecurityPolicy.Application.Documents;
using SecurityPolicy.Application.Retrieval;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Search;
using SecurityPolicy.Domain.Documents;
using SecurityPolicy.Domain.Processing;

namespace SecurityPolicy.Application.Search;

public sealed class SearchOptions
{
    public const string SectionName = "Search";

    /// <summary>Content hits fetched per search before grouping by document.</summary>
    public int CandidateChunks { get; set; } = 200;

    /// <summary>Semantic mode returns the closest documents, not "matching" ones: the number kept is bounded.</summary>
    public int SemanticDocuments { get; set; } = 30;

    public int SnippetLength { get; set; } = 280;
    public int QueryMaximumLength { get; set; } = 300;
}

public sealed record DocumentSearchQuery(
    string? Query = null,
    string? Mode = null,
    Guid? CategoryId = null,
    string? Format = null,
    string? Language = null,
    DateTimeOffset? UpdatedFrom = null,
    DateTimeOffset? UpdatedTo = null,
    string? Identifier = null,
    string? Status = null,
    string? Processing = null,
    string? Sort = null,
    int? Page = null,
    int? PageSize = null);

public interface IDocumentSearchService
{
    Task<Result<SearchResponse>> SearchAsync(DocumentSearchQuery query, CancellationToken cancellationToken);
}

/// <summary>
/// Phase 5 advanced document search (keyword, semantic, hybrid). Authorization comes first: candidate documents are
/// <see cref="DocumentAccessPolicy.FilterReadable"/> plus filters, and content search runs only over the
/// <see cref="IRetrievalScopeResolver"/> scope (readable, active, current version, active result) intersected with
/// those candidates — inside the SQL of <see cref="ISearchIndex"/>. Counts are computed from authorized results only.
/// Historical versions are never searched. Scores are used for ordering only and are never returned.
/// </summary>
internal sealed partial class DocumentSearchService(
    IApplicationDbContext db,
    IAccessSubjectResolver subjects,
    IRetrievalScopeResolver scopes,
    IRetrievalService retrieval,
    ISearchIndex index,
    IEmbeddingProvider embeddings,
    IOptions<AiOptions> aiOptions,
    IOptions<SearchOptions> options,
    ILogger<DocumentSearchService> logger) : IDocumentSearchService
{
    private static readonly string ArabicPattern = $"[{(char)0x0600}-{(char)0x06FF}]";

    private sealed record Candidate(Guid Id, string Title, string? Description, string Category, DocumentClassification Classification,
        DocumentStatus Status, string? PublicationIdentifier, string[] AlternativeIdentifiers, string? ContentType, int? VersionNumber,
        DateTimeOffset UpdatedAtUtc, DateTimeOffset CreatedAtUtc, Guid? CurrentVersionId);

    public async Task<Result<SearchResponse>> SearchAsync(DocumentSearchQuery query, CancellationToken cancellationToken)
    {
        SearchOptions settings = options.Value;
        string text = (query.Query ?? string.Empty).Trim();
        if (text.Length > settings.QueryMaximumLength)
        {
            return Errors.Validation($"Search text can be at most {settings.QueryMaximumLength} characters.", "Query");
        }

        string requested = (query.Mode ?? "hybrid").Trim().ToLowerInvariant();
        if (requested is not ("keyword" or "semantic" or "hybrid"))
        {
            return Errors.Validation("Choose keyword, semantic or hybrid search.", "Mode");
        }

        if (query.UpdatedFrom is { } f && query.UpdatedTo is { } t && f > t)
        {
            return Errors.Validation("The start date must be before the end date.", "UpdatedFrom");
        }

        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        Result<IQueryable<Document>> filtered = Filter(query, subject);
        if (!filtered.Succeeded)
        {
            return filtered.Error!;
        }

        (int page, int size) = Paging.Normalize(query.Page, query.PageSize);
        bool semanticAvailable = aiOptions.Value.Enabled;
        List<Candidate> candidates = await Project(filtered.Value).ToListAsync(cancellationToken);
        if (text.Length == 0)
        {
            // Browse with filters only.
            IEnumerable<Candidate> browse = Sort(candidates, query.Sort, relevance: null);
            List<Candidate> pageItems = [.. browse.Skip((page - 1) * size).Take(size)];
            return new SearchResponse(await MapAsync(pageItems, null, subject, cancellationToken), page, size, candidates.Count,
                requested, "filters", null, semanticAvailable);
        }

        Dictionary<Guid, Candidate> byId = candidates.ToDictionary(c => c.Id);
        HashSet<Guid> metadata = [.. candidates.Where(c => MetadataMatches(c, text)).Select(c => c.Id)];

        // Content search: the retrieval scope (authorization + current version + active result) ∩ the filtered candidates.
        RetrievalScope scope = await scopes.ResolveAsync(subject, cancellationToken);
        List<ScopeEntry> entries = [.. scope.Entries.Where(e => byId.ContainsKey(e.DocumentId))];
        var restricted = new RetrievalScope(entries);
        string modeUsed = requested;
        string? notice = null;
        List<IReadOnlyList<ScoredChunk>> lists = [];
        if (restricted.ResultIds.Length > 0)
        {
            if (requested != "semantic")
            {
                IReadOnlyList<string> terms = Terms(text);
                if (terms.Count > 0)
                {
                    lists.Add(await index.LexicalAsync(restricted.ResultIds, terms, settings.CandidateChunks, cancellationToken));
                }
            }

            if (requested != "keyword")
            {
                (IReadOnlyList<ScoredChunk>? semantic, string? problem) = await SemanticAsync(text, restricted, cancellationToken);
                if (semantic is not null)
                {
                    lists.Add(semantic);
                }
                else
                {
                    notice = problem;
                    if (requested == "semantic")
                    {
                        modeUsed = "keyword";
                        IReadOnlyList<string> terms = Terms(text);
                        if (terms.Count > 0)
                        {
                            lists.Add(await index.LexicalAsync(restricted.ResultIds, terms, settings.CandidateChunks, cancellationToken));
                        }
                    }
                    else
                    {
                        modeUsed = "keyword";
                    }
                }
            }
        }

        // Weighted reciprocal rank fusion over chunk lists, then the best chunk per document.
        int k = aiOptions.Value.Retrieval.FusionK;
        var fused = new Dictionary<Guid, double>();
        foreach (IReadOnlyList<ScoredChunk> list in lists)
        {
            for (int rank = 0; rank < list.Count; rank++)
            {
                fused[list[rank].ChunkId] = fused.GetValueOrDefault(list[rank].ChunkId) + (1.0 / (k + rank + 1));
            }
        }

        IReadOnlyList<ChunkRecord> chunks = fused.Count == 0 ? [] : await retrieval.LoadChunksAsync(fused.Keys.ToList(), restricted, cancellationToken);
        var best = new Dictionary<Guid, (ChunkRecord Chunk, double Score)>();
        foreach (ChunkRecord chunk in chunks)
        {
            double score = fused[chunk.Id];
            if (!best.TryGetValue(chunk.DocumentId, out var current) || score > current.Score)
            {
                best[chunk.DocumentId] = (chunk, score);
            }
        }

        if (modeUsed == "semantic")
        {
            // Nearest neighbours always exist; keep only the closest documents (no score threshold is claimed).
            best = best.OrderByDescending(b => b.Value.Score).Take(settings.SemanticDocuments).ToDictionary(b => b.Key, b => b.Value);
        }

        var relevance = new Dictionary<Guid, double>();
        foreach (Guid id in best.Keys.Concat(metadata).Distinct())
        {
            double content = best.TryGetValue(id, out var hit) ? hit.Score : 0;
            double meta = metadata.Contains(id) ? 1.0 / (k + 1) : 0;
            relevance[id] = content + meta;
        }

        List<Candidate> matched = [.. Sort(relevance.Keys.Select(id => byId[id]), query.Sort, relevance)];
        List<Candidate> visible = [.. matched.Skip((page - 1) * size).Take(size)];
        var snippets = visible.Where(c => best.ContainsKey(c.Id))
            .ToDictionary(c => c.Id, c => Snippet(best[c.Id].Chunk, text, settings.SnippetLength));
        List<SearchResultResponse> items = await MapAsync(visible, (id) => (snippets.GetValueOrDefault(id),
            best.ContainsKey(id) && metadata.Contains(id) ? "content+metadata" : best.ContainsKey(id) ? "content" : "metadata"), subject, cancellationToken);
        return new SearchResponse(items, page, size, matched.Count, requested, modeUsed, notice, semanticAvailable);
    }

    private async Task<(IReadOnlyList<ScoredChunk>? Hits, string? Problem)> SemanticAsync(string text, RetrievalScope scope, CancellationToken cancellationToken)
    {
        if (!aiOptions.Value.Enabled)
        {
            return (null, "Semantic search needs the local AI service, which is not enabled. Keyword results are shown.");
        }

        string space = embeddings.Model.Space;
        int embedded = await index.CountEmbeddedAsync(scope.ResultIds, space, cancellationToken);
        if (embedded == 0)
        {
            return (null, "No matching document has been indexed for semantic search yet. Keyword results are shown.");
        }

        try
        {
            EmbeddingBatch batch = await embeddings.EmbedAsync([text], EmbeddingPurpose.Query, cancellationToken);
            RetrievalOptions retrievalSettings = aiOptions.Value.Retrieval;
            SemanticSearchResult result = await index.SemanticAsync(scope.ResultIds, space, batch.Vectors[0], options.Value.CandidateChunks,
                embedded <= retrievalSettings.ExactSearchMaximumChunks, retrievalSettings.HnswEfSearch, cancellationToken);
            return (result.Hits, null);
        }
        catch (AiProviderException exception)
        {
            logger.LogWarning("Semantic search unavailable ({FailureKind}); keyword results returned.", exception.Kind);
            return (null, "Semantic search is temporarily unavailable. Keyword results are shown.");
        }
    }

    private Result<IQueryable<Document>> Filter(DocumentSearchQuery query, AccessSubject subject)
    {
        IQueryable<Document> documents = DocumentAccessPolicy.FilterReadable(db.Documents.AsNoTracking(), subject);
        string status = (query.Status ?? "Active").Trim();
        if (!subject.IsAdministrator || status.Equals("Active", StringComparison.OrdinalIgnoreCase))
        {
            documents = documents.Where(d => d.Status == DocumentStatus.Active);
        }
        else if (status.Equals("Archived", StringComparison.OrdinalIgnoreCase))
        {
            documents = documents.Where(d => d.Status == DocumentStatus.Archived);
        }
        else if (!status.Equals("All", StringComparison.OrdinalIgnoreCase))
        {
            return Errors.Validation("Choose Active, Archived or All.", "Status");
        }

        if (query.CategoryId is { } category)
        {
            documents = documents.Where(d => d.CategoryId == category);
        }

        if (!string.IsNullOrWhiteSpace(query.Format))
        {
            string? contentType = query.Format.Trim().ToLowerInvariant() switch
            {
                "pdf" => SupportedFileTypes.PdfContentType,
                "docx" => SupportedFileTypes.DocxContentType,
                _ => null
            };
            if (contentType is null)
            {
                return Errors.Validation("Choose PDF or DOCX.", "Format");
            }

            documents = documents.Where(d => db.DocumentVersions.Any(v => v.Id == d.CurrentVersionId && v.ContentType == contentType));
        }

        if (!string.IsNullOrWhiteSpace(query.Language))
        {
            // Language of the extracted text of the current version (a heuristic on the script used, not a classifier).
            string language = query.Language.Trim().ToLowerInvariant();
            if (language == "ar")
            {
                documents = documents.Where(d => db.DocumentChunks.Any(c => c.DocumentVersionId == d.CurrentVersionId && Regex.IsMatch(c.Text, ArabicPattern)));
            }
            else if (language == "en")
            {
                documents = documents.Where(d => db.DocumentChunks.Any(c => c.DocumentVersionId == d.CurrentVersionId && Regex.IsMatch(c.Text, "[A-Za-z]{3,}")));
            }
            else
            {
                return Errors.Validation("Choose English or Arabic.", "Language");
            }
        }

        if (query.UpdatedFrom is { } from)
        {
            DateTimeOffset start = from.ToUniversalTime();
            documents = documents.Where(d => d.UpdatedAtUtc >= start);
        }

        if (query.UpdatedTo is { } to)
        {
            DateTimeOffset end = to.ToUniversalTime();
            documents = documents.Where(d => d.UpdatedAtUtc <= end);
        }

        if (Paging.SearchTerm(query.Identifier) is { } identifier)
        {
            string upper = identifier.ToUpperInvariant();
            documents = documents.Where(d => (d.PublicationIdentifier != null && d.PublicationIdentifier.ToUpper().Contains(upper)) ||
                d.AlternativeIdentifiers.Any(a => a.ToUpper().Contains(upper)));
        }

        if (!string.IsNullOrWhiteSpace(query.Processing))
        {
            if (!subject.IsAdministrator)
            {
                return Errors.Validation("Processing filters are available to administrators only.", "Processing");
            }

            IQueryable<Guid> processed = db.ProcessingResults.Where(r => r.IsActive && r.ChunkCount > 0).Select(r => r.DocumentVersionId);
            documents = query.Processing.Trim().ToLowerInvariant() switch
            {
                "processed" => documents.Where(d => d.CurrentVersionId != null && processed.Contains(d.CurrentVersionId.Value)),
                "notprocessed" => documents.Where(d => d.CurrentVersionId == null || !processed.Contains(d.CurrentVersionId.Value)),
                "failed" => documents.Where(d => db.ProcessingJobs.Any(j => j.DocumentVersionId == d.CurrentVersionId &&
                    (j.Status == ProcessingJobStatus.Failed || j.Status == ProcessingJobStatus.RequiresOcr)) &&
                    (d.CurrentVersionId == null || !processed.Contains(d.CurrentVersionId.Value))),
                _ => documents.Where(_ => false)
            };
            if (query.Processing.Trim().ToLowerInvariant() is not ("processed" or "notprocessed" or "failed"))
            {
                return Errors.Validation("Choose Processed, NotProcessed or Failed.", "Processing");
            }
        }

        return Result<IQueryable<Document>>.Success(documents);
    }

    private IQueryable<Candidate> Project(IQueryable<Document> documents) =>
        from d in documents
        join v in db.DocumentVersions.AsNoTracking() on d.CurrentVersionId equals v.Id into current
        from v in current.DefaultIfEmpty()
        select new Candidate(d.Id, d.Title, d.Description, d.Category!.Name, d.Classification, d.Status, d.PublicationIdentifier,
            d.AlternativeIdentifiers, v == null ? null : v.ContentType, v == null ? null : v.VersionNumber, d.UpdatedAtUtc, d.CreatedAtUtc,
            d.CurrentVersionId);

    private static IEnumerable<Candidate> Sort(IEnumerable<Candidate> items, string? sort, Dictionary<Guid, double>? relevance) =>
        (sort ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "newest" => items.OrderByDescending(c => c.UpdatedAtUtc).ThenBy(c => c.Title, StringComparer.OrdinalIgnoreCase),
            "oldest" => items.OrderBy(c => c.UpdatedAtUtc).ThenBy(c => c.Title, StringComparer.OrdinalIgnoreCase),
            "title" => items.OrderBy(c => c.Title, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Id),
            _ when relevance is not null => items.OrderByDescending(c => relevance[c.Id]).ThenBy(c => c.Title, StringComparer.OrdinalIgnoreCase),
            _ => items.OrderByDescending(c => c.UpdatedAtUtc).ThenBy(c => c.Title, StringComparer.OrdinalIgnoreCase)
        };

    private async Task<List<SearchResultResponse>> MapAsync(List<Candidate> items, Func<Guid, (SearchSnippetResponse? Snippet, string MatchedOn)>? match,
        AccessSubject subject, CancellationToken cancellationToken)
    {
        Dictionary<Guid, string> processing = [];
        if (subject.IsAdministrator && items.Count > 0)
        {
            Guid[] versions = [.. items.Where(c => c.CurrentVersionId is not null).Select(c => c.CurrentVersionId!.Value)];
            HashSet<Guid> processed = [.. await db.ProcessingResults.AsNoTracking()
                .Where(r => versions.Contains(r.DocumentVersionId) && r.IsActive && r.ChunkCount > 0).Select(r => r.DocumentVersionId).ToListAsync(cancellationToken)];
            var latest = (await db.ProcessingJobs.AsNoTracking().Where(j => versions.Contains(j.DocumentVersionId))
                    .Select(j => new { j.DocumentVersionId, j.Generation, j.Status }).ToListAsync(cancellationToken))
                .GroupBy(j => j.DocumentVersionId).ToDictionary(g => g.Key, g => g.MaxBy(j => j.Generation)!.Status);
            foreach (Guid version in versions)
            {
                processing[version] = processed.Contains(version) ? "Processed"
                    : latest.TryGetValue(version, out ProcessingJobStatus status) ? status.ToString() : "Not processed";
            }
        }

        return items.Select(c =>
        {
            (SearchSnippetResponse? snippet, string matchedOn) = match?.Invoke(c.Id) ?? (null, "filters");
            return new SearchResultResponse(c.Id, c.Title, c.Category, c.Classification.ToString(), c.Status.ToString(), c.PublicationIdentifier,
                c.ContentType == SupportedFileTypes.PdfContentType ? "PDF" : c.ContentType == SupportedFileTypes.DocxContentType ? "DOCX" : null,
                c.VersionNumber, c.UpdatedAtUtc, matchedOn, snippet,
                subject.IsAdministrator && c.CurrentVersionId is { } v ? processing.GetValueOrDefault(v) : null);
        }).ToList();
    }

    private static bool MetadataMatches(Candidate c, string text) =>
        c.Title.Contains(text, StringComparison.OrdinalIgnoreCase) ||
        (c.Description?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false) ||
        (c.PublicationIdentifier?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false) ||
        c.AlternativeIdentifiers.Any(a => a.Contains(text, StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyList<string> Terms(string text)
    {
        IReadOnlyList<string> terms = QueryAnalyzer.Analyze(text).SearchTerms;
        return terms.Count > 0 ? terms : [.. WordRegex().Matches(text).Select(m => m.Value).Where(w => w.Length > 1).Take(QueryAnalyzer.MaximumSearchTerms)];
    }

    /// <summary>
    /// A passage of the chunk around the first occurrence of a search word, with every occurrence highlighted.
    /// Highlights are offsets (the web host renders them as encoded text inside mark elements).
    /// </summary>
    internal static SearchSnippetResponse Snippet(ChunkRecord chunk, string query, int length)
    {
        string text = chunk.Text;
        string[] words = [.. WordRegex().Matches(query).Select(m => m.Value).Where(w => w.Length > 2).Distinct(StringComparer.OrdinalIgnoreCase)];
        int first = words.Select(w => text.IndexOf(w, StringComparison.OrdinalIgnoreCase)).Where(i => i >= 0).DefaultIfEmpty(0).Min();
        int start = Math.Max(0, first - (length / 3));
        if (start > 0)
        {
            int space = text.IndexOf(' ', start);
            start = space > 0 && space < first ? space + 1 : start;
        }

        int end = Math.Min(text.Length, start + length);
        string window = (start > 0 ? "…" : string.Empty) + text[start..end].Replace('\n', ' ') + (end < text.Length ? "…" : string.Empty);
        var highlights = new List<SearchHighlightResponse>();
        foreach (string word in words)
        {
            int at = 0;
            while ((at = window.IndexOf(word, at, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                highlights.Add(new SearchHighlightResponse(at, word.Length));
                at += word.Length;
            }
        }

        // Merge overlapping ranges so rendering never nests highlights.
        var merged = new List<SearchHighlightResponse>();
        foreach (SearchHighlightResponse h in highlights.OrderBy(h => h.Start))
        {
            if (merged.Count > 0 && h.Start <= merged[^1].Start + merged[^1].Length)
            {
                SearchHighlightResponse last = merged[^1];
                merged[^1] = last with { Length = Math.Max(last.Length, h.Start + h.Length - last.Start) };
            }
            else
            {
                merged.Add(h);
            }
        }

        return new SearchSnippetResponse(window, merged, chunk.SourceReference);
    }

    [GeneratedRegex(@"[\p{L}\p{N}][\p{L}\p{N}\-\.]*")]
    private static partial Regex WordRegex();
}
