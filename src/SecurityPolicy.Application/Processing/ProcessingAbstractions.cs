using System.Globalization;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Documents;
using SecurityPolicy.Domain.Documents;
using SecurityPolicy.Domain.Processing;

namespace SecurityPolicy.Application.Processing;

/// <summary>A job claimed by this worker, identified by its lease token.</summary>
public sealed record ClaimedJob(Guid JobId, Guid LeaseToken, int AttemptCount);

/// <summary>
/// PostgreSQL-backed durable queue operations. Claiming is atomic (FOR UPDATE SKIP LOCKED in a single short
/// statement); every state change made by a worker is conditional on its lease token, so a worker that lost its
/// lease cannot overwrite the job.
/// </summary>
public interface IProcessingJobQueue
{
    Task<ClaimedJob?> ClaimNextAsync(string workerIdentifier, CancellationToken cancellationToken);

    /// <summary>Extends the lease; false when the lease is no longer held (the worker must stop).</summary>
    Task<bool> RenewLeaseAsync(Guid jobId, Guid leaseToken, CancellationToken cancellationToken);

    Task<bool> SetStageAsync(Guid jobId, Guid leaseToken, ProcessingStage stage, CancellationToken cancellationToken);

    /// <summary>Returns jobs with an expired lease to Pending (or Failed when attempts are exhausted).</summary>
    Task<IReadOnlyList<RecoveredJob>> RecoverAbandonedAsync(CancellationToken cancellationToken);

    /// <summary>Graceful shutdown: hands a job back to the queue without consuming an attempt.</summary>
    Task ReleaseAsync(Guid jobId, Guid leaseToken, CancellationToken cancellationToken);

    /// <summary>Loads the job tracked and row-locked (SELECT … FOR UPDATE) inside the caller's transaction.</summary>
    Task<DocumentProcessingJob?> LockForUpdateAsync(Guid jobId, CancellationToken cancellationToken);
}

public sealed record RecoveredJob(Guid JobId, Guid DocumentId, Guid DocumentVersionId, ProcessingJobStatus NewStatus);

/// <summary>In-process wake-up hint so a new job starts without waiting for the next poll. Not a source of truth.</summary>
public interface IProcessingSignal
{
    void Notify();

    Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>
/// Formats verifiable source references for chunks (used by previews now, citations in Phase 4). Only locations
/// that were actually extracted are used: pages for PDF, paragraph and table/row ordinals for DOCX.
/// </summary>
public static class CitationFormatter
{
    public const string FrontMatterLabel = "Front matter";
    private const int MaximumListedSections = 3;

    /// <summary>A single-section reference (also the form used for pipeline 1.0 chunks, which have no structure).</summary>
    public static string SourceReference(int? startPage, int? endPage, string? sectionHeading, int? firstParagraph, int? lastParagraph)
    {
        var parts = new List<string>(3);
        AddPages(parts, startPage, endPage);
        if (!string.IsNullOrWhiteSpace(sectionHeading))
        {
            parts.Add($"Section “{sectionHeading}”");
        }

        AddParagraphs(parts, startPage, firstParagraph, lastParagraph);
        return parts.Count == 0 ? "Document text" : string.Join(", ", parts);
    }

    /// <summary>
    /// Reference for a whole chunk. With structure (pipeline 2.0+) every section that contributes new content is
    /// named — never only the first — and DOCX table rows are cited; without it the single-section form is used.
    /// </summary>
    public static string SourceReference(int? startPage, int? endPage, string? sectionHeading, int? firstParagraph, int? lastParagraph,
        ChunkStructure? structure)
    {
        if (structure is null)
        {
            return SourceReference(startPage, endPage, sectionHeading, firstParagraph, lastParagraph);
        }

        var parts = new List<string>(4);
        AddPages(parts, startPage, endPage);
        // Sections with new content; a span holding only a heading (e.g. the title, or a parent heading directly
        // followed by its first subsection) is named only when nothing else is.
        List<ChunkSection> cited = structure.Sections.Where(s => !s.IsOverlapOnly).ToList();
        if (cited.Any(HasText))
        {
            cited = cited.Where(HasText).ToList();
        }

        if (cited.Any(s => s.IsFrontMatter))
        {
            parts.Add(FrontMatterLabel);
        }

        List<string> headings = cited.Where(s => !s.IsFrontMatter && s.Heading is not null).Select(s => s.Heading!).Distinct(StringComparer.Ordinal).ToList();
        if (headings.Count == 1)
        {
            parts.Add($"Section “{headings[0]}”");
        }
        else if (headings.Count > 1)
        {
            string listed = string.Join(", ", headings.Take(MaximumListedSections).Select(h => $"“{h}”"));
            parts.Add(headings.Count > MaximumListedSections
                ? string.Create(CultureInfo.InvariantCulture, $"Sections {listed} and {headings.Count - MaximumListedSections} more")
                : $"Sections {listed}");
        }

        AddParagraphs(parts, startPage, firstParagraph, lastParagraph);
        foreach (ChunkTable table in structure.Tables)
        {
            parts.Add(table.FirstRowIndex == table.LastRowIndex
                ? string.Create(CultureInfo.InvariantCulture, $"Table {table.TableIndex}, Row {table.FirstRowIndex}")
                : string.Create(CultureInfo.InvariantCulture, $"Table {table.TableIndex}, Rows {table.FirstRowIndex}–{table.LastRowIndex}"));
        }

        return parts.Count == 0 ? "Document text" : string.Join(", ", parts);
    }

    /// <summary>Reference for one covered section of a chunk: what an answer should cite when that section supports it.</summary>
    public static string SectionReference(ChunkSection section) =>
        section.IsFrontMatter
            ? JoinOrDefault(Pages(section.StartPage, section.EndPage), FrontMatterLabel, Paragraphs(section.StartPage, section.FirstParagraphIndex, section.LastParagraphIndex))
            : SourceReference(section.StartPage, section.EndPage, section.Heading, section.FirstParagraphIndex, section.LastParagraphIndex);

    private static bool HasText(ChunkSection s) => !(s.HeadingBlockIndex == s.FirstBlockIndex && s.FirstBlockIndex == s.LastBlockIndex);

    private static string JoinOrDefault(params string?[] parts) =>
        string.Join(", ", parts.Where(p => !string.IsNullOrEmpty(p)));

    private static void AddPages(List<string> parts, int? startPage, int? endPage)
    {
        if (Pages(startPage, endPage) is { } pages)
        {
            parts.Add(pages);
        }
    }

    private static void AddParagraphs(List<string> parts, int? startPage, int? firstParagraph, int? lastParagraph)
    {
        if (Paragraphs(startPage, firstParagraph, lastParagraph) is { } paragraphs)
        {
            parts.Add(paragraphs);
        }
    }

    private static string? Pages(int? startPage, int? endPage) => startPage is not { } sp ? null
        : endPage is { } ep && ep != sp
            ? string.Create(CultureInfo.InvariantCulture, $"Pages {sp}–{ep}")
            : string.Create(CultureInfo.InvariantCulture, $"Page {sp}");

    private static string? Paragraphs(int? startPage, int? firstParagraph, int? lastParagraph) =>
        startPage is not null || firstParagraph is not { } fp ? null
        : lastParagraph is { } lp && lp != fp
            ? string.Create(CultureInfo.InvariantCulture, $"Paragraphs {fp}–{lp}")
            : string.Create(CultureInfo.InvariantCulture, $"Paragraph {fp}");
}

/// <summary>
/// Phase 4 integration point. Chunks eligible for retrieval belong to the <em>active</em> result of the document's
/// <em>current</em> version and to a document the caller can read (archived documents are excluded for everyone
/// but administrators by <see cref="DocumentAccessPolicy.FilterReadable"/>). Older versions and superseded
/// generations are never returned, so old content is never presented as belonging to a newer version.
/// </summary>
public static class RetrievalQueries
{
    public static IQueryable<DocumentChunk> RetrievableChunks(IApplicationDbContext db, AccessSubject subject, bool includeArchivedForAdministrators = false)
    {
        IQueryable<Document> readable = DocumentAccessPolicy.FilterReadable(db.Documents, subject);
        if (!includeArchivedForAdministrators)
        {
            readable = readable.Where(d => d.Status == DocumentStatus.Active);
        }

        return from chunk in db.DocumentChunks
               join result in db.ProcessingResults on chunk.ResultId equals result.Id
               join document in readable on chunk.DocumentId equals document.Id
               where result.IsActive && document.CurrentVersionId == chunk.DocumentVersionId
               select chunk;
    }

    /// <summary>
    /// Parent-child retrieval: the blocks of a whole section (including its subsections) that a retrieved chunk
    /// covers, in reading order, so a precise chunk can be expanded to its broader section. The section text is
    /// read from the stored blocks; nothing is duplicated. <paramref name="chunk"/> must come from
    /// <see cref="RetrievableChunks"/> (which applies the access policy) and <paramref name="section"/> from its
    /// <see cref="DocumentChunk.Structure"/>; the query is bounded to that chunk's result.
    /// </summary>
    public static IQueryable<ExtractedContentBlock> SectionBlocks(IApplicationDbContext db, DocumentChunk chunk, ChunkSection section)
    {
        int first = section.HeadingBlockIndex ?? 0;
        int end = section.SectionEndBlockIndex;
        return db.ContentBlocks.Where(b => b.ResultId == chunk.ResultId && b.BlockIndex >= first && b.BlockIndex < end)
            .OrderBy(b => b.BlockIndex);
    }
}
