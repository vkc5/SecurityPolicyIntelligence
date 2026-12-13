using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Audit;
using SecurityPolicy.Application.Common;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Domain.Ai;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Domain.Documents;
using SecurityPolicy.Domain.Processing;

namespace SecurityPolicy.Application.Documents;

public interface IDocumentDeletionService
{
    Task<Result<DocumentDeletionImpactResponse>> GetImpactAsync(Guid id, CancellationToken cancellationToken);
    Task<Result<DocumentDeletedResponse>> DeleteAsync(Guid id, DeleteDocumentRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Permanent deletion of an <b>archived</b> document (administrators only; archive first, then delete). In one
/// transaction it removes everything derived from the document — answers that cited it (and later answers that used
/// those as conversation context), citations, vectors, embedding jobs, chunks, extracted blocks, processing results
/// and jobs, permissions, versions and the document — then deletes the stored files. Conversations themselves are kept;
/// removed answers show a fixed notice. The audit record keeps the id, title and counts, never document content.
/// Refused while processing or indexing of the document is still pending or running.
/// </summary>
internal sealed class DocumentDeletionService(
    IApplicationDbContext db,
    IAccessSubjectResolver subjects,
    IDocumentStorage storage,
    IAuditService audit,
    ILogger<DocumentDeletionService> logger) : IDocumentDeletionService
{
    private sealed record Plan(Document Document, string? BlockedReason, List<string> Files, int Chunks, int Vectors, List<Guid> Answers, int Conversations);

    public async Task<Result<DocumentDeletionImpactResponse>> GetImpactAsync(Guid id, CancellationToken cancellationToken)
    {
        Result<Plan> plan = await PlanAsync(id, cancellationToken);
        if (!plan.Succeeded)
        {
            return plan.Error!;
        }

        Plan p = plan.Value;
        return new DocumentDeletionImpactResponse(p.Document.Id, p.Document.Title, p.Document.Status.ToString(), p.BlockedReason is null,
            p.BlockedReason, p.Files.Count, p.Chunks, p.Vectors, p.Document.Permissions.Count, p.Answers.Count, p.Conversations);
    }

    public async Task<Result<DocumentDeletedResponse>> DeleteAsync(Guid id, DeleteDocumentRequest request, CancellationToken cancellationToken)
    {
        Result<Plan> planned = await PlanAsync(id, cancellationToken);
        if (!planned.Succeeded)
        {
            return planned.Error!;
        }

        Plan plan = planned.Value;
        if (plan.BlockedReason is not null)
        {
            return Errors.Conflict(plan.BlockedReason, ErrorCodes.DocumentNotDeletable);
        }

        // Typed confirmation, checked on the server: the exact title (surrounding spaces ignored).
        if (!string.Equals((request.ConfirmTitle ?? string.Empty).Trim(), plan.Document.Title.Trim(), StringComparison.Ordinal))
        {
            return Errors.Validation("Type the document title exactly to confirm the permanent deletion.", nameof(request.ConfirmTitle));
        }

        string title = plan.Document.Title;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            // Re-check inside the transaction: nothing may have started processing or indexing meanwhile.
            if (await BlockedAsync(id, cancellationToken) is { } blocked)
            {
                return Errors.Conflict(blocked, ErrorCodes.DocumentNotDeletable);
            }

            Guid[] answers = [.. plan.Answers];
            List<ConversationMessage> derived = await db.ConversationMessages.Where(m => answers.Contains(m.Id)).ToListAsync(cancellationToken);
            foreach (ConversationMessage message in derived)
            {
                message.RemoveForDeletedSource();
            }

            await db.SaveChangesAsync(cancellationToken);
            await db.MessageCitations.Where(c => answers.Contains(c.MessageId) || c.DocumentId == id).ExecuteDeleteAsync(cancellationToken);
            await db.ChunkEmbeddings.Where(e => e.DocumentId == id).ExecuteDeleteAsync(cancellationToken);
            await db.EmbeddingJobs.Where(j => j.DocumentId == id).ExecuteDeleteAsync(cancellationToken);
            await db.DocumentChunks.Where(c => c.DocumentId == id).ExecuteDeleteAsync(cancellationToken);
            Guid[] results = await db.ProcessingResults.Where(r => r.DocumentId == id).Select(r => r.Id).ToArrayAsync(cancellationToken);
            await db.ContentBlocks.Where(b => results.Contains(b.ResultId)).ExecuteDeleteAsync(cancellationToken);
            await db.ProcessingResults.Where(r => r.DocumentId == id).ExecuteDeleteAsync(cancellationToken);
            await db.ProcessingJobs.Where(j => j.DocumentId == id).ExecuteDeleteAsync(cancellationToken);
            await db.DocumentPermissions.Where(p => p.DocumentId == id).ExecuteDeleteAsync(cancellationToken);
            // Phase 5: personal references to the document (bookmarks, notifications) go with it.
            await db.DocumentBookmarks.Where(b => b.DocumentId == id).ExecuteDeleteAsync(cancellationToken);
            await db.Notifications.Where(n => n.DocumentId == id).ExecuteDeleteAsync(cancellationToken);
            // Evaluation answers that cited the document may contain its text: the text is removed, the scores stay.
            await db.EvaluationResults.Where(r => r.CitedDocumentIds.Contains(id))
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Answer, "[Removed: a cited document was permanently deleted.]"), cancellationToken);
            await db.Documents.Where(d => d.Id == id).ExecuteUpdateAsync(s => s.SetProperty(d => d.CurrentVersionId, (Guid?)null), cancellationToken);
            await db.DocumentVersions.Where(v => v.DocumentId == id).ExecuteDeleteAsync(cancellationToken);
            await db.Documents.Where(d => d.Id == id).ExecuteDeleteAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        // Files go after the commit: a failure leaves an orphaned file (logged), never a document without its file.
        int deletedFiles = 0, failedFiles = 0;
        foreach (string file in plan.Files)
        {
            try
            {
                await storage.DeleteAsync(file);
                deletedFiles++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failedFiles++;
                logger.LogWarning("A stored file of a deleted document could not be removed ({StoredFileIdentifier}).", file);
            }
        }

        await audit.RecordAsync(AuditActions.DocumentDeleted, AuditOutcome.Success, "Document", id.ToString(), new Dictionary<string, string?>
        {
            ["title"] = title,
            ["versions"] = plan.Files.Count.ToString(CultureInfo.InvariantCulture),
            ["chunks"] = plan.Chunks.ToString(CultureInfo.InvariantCulture),
            ["answersRemoved"] = plan.Answers.Count.ToString(CultureInfo.InvariantCulture),
            ["filesNotDeleted"] = failedFiles.ToString(CultureInfo.InvariantCulture)
        }, cancellationToken: CancellationToken.None);
        return new DocumentDeletedResponse(id, plan.Files.Count, plan.Answers.Count, deletedFiles, failedFiles);
    }

    private async Task<Result<Plan>> PlanAsync(Guid id, CancellationToken cancellationToken)
    {
        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        if (!subject.IsAdministrator)
        {
            return Errors.Forbidden();
        }

        Document? document = await db.Documents.AsNoTracking().Include(d => d.Permissions).SingleOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (document is null)
        {
            return Errors.NotFound("document");
        }

        string? blocked = !document.CanBeDeleted
            ? "Only archived documents can be deleted. Archive the document first."
            : await BlockedAsync(id, cancellationToken);
        List<string> files = await db.DocumentVersions.AsNoTracking().Where(v => v.DocumentId == id).Select(v => v.StoredFileIdentifier).ToListAsync(cancellationToken);
        int chunks = await db.DocumentChunks.CountAsync(c => c.DocumentId == id, cancellationToken);
        int vectors = await db.ChunkEmbeddings.CountAsync(e => e.DocumentId == id, cancellationToken);
        (List<Guid> answers, int conversations) = await DerivedAnswersAsync(id, cancellationToken);
        return new Plan(document, blocked, files, chunks, vectors, answers, conversations);
    }

    private async Task<string?> BlockedAsync(Guid id, CancellationToken cancellationToken)
    {
        if (await db.ProcessingJobs.AnyAsync(j => j.DocumentId == id &&
                (j.Status == ProcessingJobStatus.Pending || j.Status == ProcessingJobStatus.Processing), cancellationToken))
        {
            return "The document is still being processed. Cancel the processing job or wait until it finishes.";
        }

        return await db.EmbeddingJobs.AnyAsync(j => j.DocumentId == id &&
                (j.Status == EmbeddingJobStatus.Pending || j.Status == EmbeddingJobStatus.Running), cancellationToken)
            ? "The document is still being indexed for the AI assistant. Cancel the indexing job or wait until it finishes."
            : null;
    }

    /// <summary>
    /// Answers that cited the document, plus later answers in the same conversations that used any of them as context
    /// (transitively, in message order) — their text may carry the document's content.
    /// </summary>
    private async Task<(List<Guid> Answers, int Conversations)> DerivedAnswersAsync(Guid id, CancellationToken cancellationToken)
    {
        var citing = (await db.MessageCitations.AsNoTracking().Where(c => c.DocumentId == id).Select(c => c.MessageId).Distinct()
            .ToListAsync(cancellationToken)).ToHashSet();
        if (citing.Count == 0)
        {
            return ([], 0);
        }

        Guid[] seed = [.. citing];
        List<Guid> conversations = await db.ConversationMessages.AsNoTracking().Where(m => seed.Contains(m.Id))
            .Select(m => m.ConversationId).Distinct().ToListAsync(cancellationToken);
        var answers = await db.ConversationMessages.AsNoTracking()
            .Where(m => conversations.Contains(m.ConversationId) && m.Role == ConversationRole.Assistant)
            .OrderBy(m => m.ConversationId).ThenBy(m => m.Sequence)
            .Select(m => new { m.Id, m.PartsJson }).ToListAsync(cancellationToken);
        var removed = new HashSet<Guid>(citing);
        foreach (var answer in answers)
        {
            if (!removed.Contains(answer.Id) && Context(answer.PartsJson).Any(removed.Contains))
            {
                removed.Add(answer.Id);
            }
        }

        return ([.. removed], conversations.Count);
    }

    /// <summary>Context answer ids stored with an answer ({ "parts": …, "context": [ids] }); the Phase 4 array format has none.</summary>
    private static IEnumerable<Guid> Context(string? partsJson)
    {
        if (string.IsNullOrWhiteSpace(partsJson) || partsJson.TrimStart().StartsWith('['))
        {
            return [];
        }

        using JsonDocument json = JsonDocument.Parse(partsJson);
        return json.RootElement.TryGetProperty("context", out JsonElement context) && context.ValueKind == JsonValueKind.Array
            ? context.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String && Guid.TryParse(e.GetString(), out _))
                .Select(e => Guid.Parse(e.GetString()!)).ToList()
            : [];
    }
}
