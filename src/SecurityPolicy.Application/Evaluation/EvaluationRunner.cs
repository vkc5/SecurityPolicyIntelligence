using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Ai;
using SecurityPolicy.Application.Assistant;
using SecurityPolicy.Application.Audit;
using SecurityPolicy.Application.Common;
using SecurityPolicy.Application.Documents;
using SecurityPolicy.Application.Processing;
using SecurityPolicy.Application.Retrieval;
using SecurityPolicy.Contracts.Evaluation;
using SecurityPolicy.Domain.Ai;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Domain.Documents;
using SecurityPolicy.Domain.Evaluation;
using SecurityPolicy.Domain.Identity;

namespace SecurityPolicy.Application.Evaluation;

/// <summary>Wakes the evaluation worker when a run is queued.</summary>
public interface IEvaluationSignal
{
    void Notify();

    Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken);
}

public sealed class EvaluationOptions
{
    public const string SectionName = "Evaluation";

    /// <summary>Runs evaluation runs in the API process (one at a time). Off: runs stay queued.</summary>
    public bool WorkerEnabled { get; set; } = true;

    public int PollIntervalSeconds { get; set; } = 10;
}

public interface IEvaluationRunner
{
    /// <summary>Claims the oldest pending run, if any, and executes it. False when nothing was pending.</summary>
    Task<bool> RunNextAsync(CancellationToken cancellationToken);

    /// <summary>Runs left "Running" by a stopped process are marked Failed (they cannot be resumed reliably).</summary>
    Task<int> RecoverInterruptedAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Executes evaluation runs question by question through the same assistant pipeline as employees
/// (<see cref="IAssistantService.AnswerOnceAsync"/>), with the authorization scope of the administrator who requested
/// the run — re-checked when the run starts. Nothing is stored in conversations or the operational analytics. The run
/// shares the GPU gate with the assistant, so it never takes more than one generation slot. Cancellation is checked
/// between questions.
/// </summary>
internal sealed class EvaluationRunner(
    IApplicationDbContext db,
    IAssistantService assistant,
    IRetrievalService retrieval,
    IRetrievalScopeResolver scopes,
    IGenerationRouter router,
    IAiRuntimeSettings runtime,
    IEmbeddingProvider embeddings,
    IAuditService audit,
    IOptions<AiOptions> aiOptions,
    IOptions<DocumentProcessingOptions> processingOptions,
    TimeProvider clock,
    ILogger<EvaluationRunner> logger) : IEvaluationRunner
{
    private static readonly AuditActor System = new(null, "system");

    public async Task<int> RecoverInterruptedAsync(CancellationToken cancellationToken)
    {
        List<EvaluationRun> running = await db.EvaluationRuns.Where(r => r.Status == EvaluationRunStatus.Running).ToListAsync(cancellationToken);
        foreach (EvaluationRun run in running)
        {
            run.Finish(EvaluationRunStatus.Failed, "Interrupted: the API stopped during the run. Start a new run.", clock.GetUtcNow());
        }

        await db.SaveChangesAsync(cancellationToken);
        return running.Count;
    }

    public async Task<bool> RunNextAsync(CancellationToken cancellationToken)
    {
        EvaluationRun? run = await db.EvaluationRuns.Where(r => r.Status == EvaluationRunStatus.Pending)
            .OrderBy(r => r.CreatedAtUtc).FirstOrDefaultAsync(cancellationToken);
        if (run is null)
        {
            return false;
        }

        AccessSubject? subject = await RequesterAsync(run.RequestedByUserId, cancellationToken);
        if (subject is null || !aiOptions.Value.Enabled)
        {
            run.Finish(EvaluationRunStatus.Failed, subject is null
                ? "The administrator who requested the run is no longer an active administrator."
                : "The AI features are not enabled.", clock.GetUtcNow());
            await db.SaveChangesAsync(cancellationToken);
            await AuditFinishedAsync(run);
            return true;
        }

        // The run uses the generation profile captured when it was created, for every question, whatever the global
        // setting is now. Runs queued before the hybrid AI enhancement capture the active profile here.
        GenerationProfile? profile = GenerationProfile.FromJson(run.RequestedGeneration);
        if (profile is null)
        {
            profile = (await runtime.GetAsync(cancellationToken)).ActiveProfile with { FallbackToLocal = false };
            run.CaptureGeneration(profile.Provider, profile.ToJson(), null);
        }

        IGenerationSession session = await router.BeginAsync(profile, run.Id, cancellationToken);
        RetrievalScope scope = await scopes.ResolveAsync(subject, cancellationToken);
        AiOptions ai = aiOptions.Value;
        string configuration = JsonSerializer.Serialize(new
        {
            ai.Retrieval,
            Assistant = new
            {
                ai.Assistant.QueryUnderstandingEnabled,
                ai.Assistant.MaximumCorrectionAttempts,
                ai.Assistant.QuestionMaximumLength
            },
            Generation = new { profile.Provider, profile.Model, profile.ContextTokens, profile.ThinkingEnabled, profile.MaximumOutputTokens }
        });
        run.Start(profile.Model, embeddings.Model.Space, processingOptions.Value.PipelineVersion, configuration,
            scope.Entries.Select(e => e.DocumentId).Distinct().Count(), clock.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Evaluation run {EvaluationRunId} started ({Cases} questions).", run.Id, run.TotalCases);

        List<EvaluationCase> cases = await db.EvaluationCases.AsNoTracking().Where(c => c.DatasetId == run.DatasetId)
            .OrderBy(c => c.Ordinal).ToListAsync(cancellationToken);
        HashSet<Guid> done = [.. await db.EvaluationResults.Where(r => r.RunId == run.Id).Select(r => r.CaseId).ToListAsync(cancellationToken)];
        int completed = done.Count;
        foreach (EvaluationCase evaluationCase in cases.Where(c => !done.Contains(c.Id)))
        {
            bool cancelled = await db.EvaluationRuns.AsNoTracking().Where(r => r.Id == run.Id).Select(r => r.CancellationRequested).SingleAsync(cancellationToken);
            if (cancelled)
            {
                run.Finish(EvaluationRunStatus.Cancelled, $"Cancelled after {completed} of {run.TotalCases} questions.", clock.GetUtcNow());
                await db.SaveChangesAsync(cancellationToken);
                await AuditFinishedAsync(run);
                return true;
            }

            EvaluationResult result;
            try
            {
                result = await EvaluateAsync(run, evaluationCase, subject, session, cancellationToken);
            }
            catch (AiProviderException exception) when (exception.Kind is AiFailureKind.BudgetExhausted or AiFailureKind.InsufficientBalance)
            {
                // Paid runs stop instead of recording an error for every remaining question; partial results are kept.
                run.Finish(EvaluationRunStatus.Failed, exception.Kind == AiFailureKind.BudgetExhausted
                    ? $"Stopped after {completed} of {run.TotalCases} questions: the application spending limit for external AI was reached."
                    : $"Stopped after {completed} of {run.TotalCases} questions: the DeepSeek account balance is insufficient.", clock.GetUtcNow());
                await db.SaveChangesAsync(cancellationToken);
                await AuditFinishedAsync(run);
                return true;
            }

            db.EvaluationResults.Add(result);
            run.Progress(++completed);
            await db.SaveChangesAsync(cancellationToken);
        }

        run.Finish(EvaluationRunStatus.Completed, null, clock.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);
        await AuditFinishedAsync(run);
        logger.LogInformation("Evaluation run {EvaluationRunId} completed.", run.Id);
        return true;
    }

    private async Task<EvaluationResult> EvaluateAsync(EvaluationRun run, EvaluationCase evaluationCase, AccessSubject subject, IGenerationSession session,
        CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            SingleAnswer answer = await assistant.AnswerOnceAsync(evaluationCase.Question, subject, cancellationToken, session);
            if (answer.Failure is AiFailureKind.BudgetExhausted or AiFailureKind.InsufficientBalance)
            {
                throw new AiProviderException(answer.Failure.Value, "The external AI budget or balance is exhausted.");
            }

            int latency = (int)watch.ElapsedMilliseconds;
            RetrievalOutcome retrieved = await retrieval.RetrieveAsync(evaluationCase.Question, subject, RetrievalMode.Hybrid, cancellationToken);
            Guid[] retrievedDocuments = [.. retrieved.Evidence.Select(e => e.Chunk.DocumentId).Distinct()];
            CaseScore score = EvaluationScoring.Score(evaluationCase, answer.Status, answer.Content, answer.CitedDocumentIds, retrievedDocuments);
            return new EvaluationResult(run.Id, evaluationCase.Id, evaluationCase.Ordinal, answer.Status.ToString(), answer.Content,
                [.. answer.CitedDocumentIds], answer.CitedDocumentIds.Count, retrievedDocuments, score.OutcomeCorrect, score.RetrievalHit,
                score.CitationPrecision, score.RequiredFound, score.RequiredTotal, score.ForbiddenFound, score.Verdict,
                score.Verdict == AutomatedVerdict.Error ? "The AI model was unavailable or busy." : null, latency, clock.GetUtcNow());
        }
        catch (AiProviderException exception) when (exception.Kind is not (AiFailureKind.BudgetExhausted or AiFailureKind.InsufficientBalance))
        {
            logger.LogWarning("Evaluation question failed ({FailureKind}).", exception.Kind);
            return new EvaluationResult(run.Id, evaluationCase.Id, evaluationCase.Ordinal, nameof(AnswerStatus.Unavailable), null, [], 0, [],
                null, null, null, 0, evaluationCase.RequiredTerms.Length, 0, AutomatedVerdict.Error,
                "AI provider error: " + exception.Kind.ToString(), (int)watch.ElapsedMilliseconds, clock.GetUtcNow());
        }
    }

    private async Task<AccessSubject?> RequesterAsync(Guid userId, CancellationToken cancellationToken)
    {
        ApplicationUser? user = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user is not { Status: AccountStatus.Active })
        {
            return null;
        }

        List<Guid> roleIds = await db.UserRoles.Where(ur => ur.UserId == userId).Select(ur => ur.RoleId).ToListAsync(cancellationToken);
        bool administrator = await db.Roles.AnyAsync(r => roleIds.Contains(r.Id) && r.Name == SystemRoles.Administrator, cancellationToken);
        return administrator ? new AccessSubject(userId, true, roleIds) : null;
    }

    private Task AuditFinishedAsync(EvaluationRun run) =>
        audit.RecordAsync(AuditActions.EvaluationRunFinished, run.Status == EvaluationRunStatus.Completed ? AuditOutcome.Success : AuditOutcome.Failure,
            "EvaluationRun", run.Id.ToString(), new Dictionary<string, string?>
            {
                ["status"] = run.Status.ToString(),
                ["completed"] = run.CompletedCases.ToString(CultureInfo.InvariantCulture),
                ["total"] = run.TotalCases.ToString(CultureInfo.InvariantCulture),
                ["model"] = run.GenerationModel,
                ["provider"] = run.GenerationProvider
            }, System, CancellationToken.None);
}

public interface IAnalyticsService
{
    Task<Result<AssistantAnalyticsResponse>> GetAsync(DateTimeOffset? fromUtc, DateTimeOffset? toUtc, CancellationToken cancellationToken);
    Task<Result<string>> ExportCsvAsync(DateTimeOffset? fromUtc, DateTimeOffset? toUtc, CancellationToken cancellationToken);
}

/// <summary>
/// Operational assistant analytics for administrators: aggregates over stored answers (status, latency, feedback) and
/// citations. Never reads or returns questions, answers or conversation titles, and never groups by user.
/// </summary>
internal sealed class AnalyticsService(IApplicationDbContext db, IAccessSubjectResolver subjects, IAuditService audit, TimeProvider clock) : IAnalyticsService
{
    public const int MaximumDays = 366;

    public async Task<Result<AssistantAnalyticsResponse>> GetAsync(DateTimeOffset? fromUtc, DateTimeOffset? toUtc, CancellationToken cancellationToken)
    {
        if (!(await subjects.ResolveAsync(cancellationToken)).IsAdministrator)
        {
            return Errors.Forbidden();
        }

        DateTimeOffset to = (toUtc ?? clock.GetUtcNow()).ToUniversalTime();
        DateTimeOffset from = (fromUtc ?? to.AddDays(-30)).ToUniversalTime();
        if (from > to || (to - from).TotalDays > MaximumDays)
        {
            return Errors.Validation($"Choose a period of at most {MaximumDays} days with the start before the end.", "From");
        }

        var answers = await db.ConversationMessages.AsNoTracking()
            .Where(m => m.Role == ConversationRole.Assistant && m.CreatedAtUtc >= from && m.CreatedAtUtc <= to)
            .Select(m => new { m.Status, m.Feedback, m.CreatedAtUtc, m.RetrievalMilliseconds, m.GenerationMilliseconds, m.ConversationId })
            .ToListAsync(cancellationToken);
        Guid[] conversationIds = [.. answers.Select(a => a.ConversationId).Distinct()];
        int users = await db.Conversations.AsNoTracking().Where(c => conversationIds.Contains(c.Id)).Select(c => c.OwnerUserId).Distinct().CountAsync(cancellationToken);

        int Count(AnswerStatus status) => answers.Count(a => a.Status == status);
        List<int> latency = [.. answers.Where(a => a.Status is AnswerStatus.Answered or AnswerStatus.InsufficientEvidence or AnswerStatus.ClarificationNeeded or AnswerStatus.Conflict)
            .Where(a => a.GenerationMilliseconds is not null || a.RetrievalMilliseconds is not null)
            .Select(a => (a.RetrievalMilliseconds ?? 0) + (a.GenerationMilliseconds ?? 0)).Order()];
        List<DailyUsageResponse> daily = [.. answers.GroupBy(a => DateOnly.FromDateTime(a.CreatedAtUtc.UtcDateTime)).OrderBy(g => g.Key)
            .Select(g => new DailyUsageResponse(g.Key, g.Count(), g.Count(a => a.Status == AnswerStatus.Answered),
                g.Count(a => a.Status == AnswerStatus.InsufficientEvidence), g.Count(a => a.Status == AnswerStatus.Unavailable)))];

        DateTimeOffset start = from, end = to;
        var cited = await (from c in db.MessageCitations.AsNoTracking()
                           join m in db.ConversationMessages.AsNoTracking() on c.MessageId equals m.Id
                           where m.CreatedAtUtc >= start && m.CreatedAtUtc <= end
                           group c by c.DocumentId into g
                           select new { DocumentId = g.Key, Citations = g.Count(), Answers = g.Select(x => x.MessageId).Distinct().Count() })
            .OrderByDescending(x => x.Citations).Take(10).ToListAsync(cancellationToken);
        Guid[] documentIds = [.. cited.Select(c => c.DocumentId)];
        Dictionary<Guid, string> titles = await db.Documents.AsNoTracking().Where(d => documentIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, d => d.Title, cancellationToken);

        return new AssistantAnalyticsResponse(from, to, answers.Count, Count(AnswerStatus.Answered), Count(AnswerStatus.InsufficientEvidence),
            Count(AnswerStatus.ClarificationNeeded), Count(AnswerStatus.Conflict), Count(AnswerStatus.Unavailable), Count(AnswerStatus.Rejected),
            Count(AnswerStatus.Conversational), answers.Count(a => a.Feedback == AnswerFeedback.Helpful), answers.Count(a => a.Feedback == AnswerFeedback.NotHelpful),
            users, EvaluationScoring.Percentile(latency, 0.5), EvaluationScoring.Percentile(latency, 0.95), daily,
            cited.Select(c => new CitedDocumentUsageResponse(c.DocumentId, titles.GetValueOrDefault(c.DocumentId, "(deleted document)"), c.Citations, c.Answers)).ToList());
    }

    public async Task<Result<string>> ExportCsvAsync(DateTimeOffset? fromUtc, DateTimeOffset? toUtc, CancellationToken cancellationToken)
    {
        Result<AssistantAnalyticsResponse> analytics = await GetAsync(fromUtc, toUtc, cancellationToken);
        if (!analytics.Succeeded)
        {
            return analytics.Error!;
        }

        var csv = new System.Text.StringBuilder();
        csv.AppendLine(Csv.Row("Date (UTC)", "Questions", "Answered", "Insufficient evidence", "Errors"));
        foreach (DailyUsageResponse day in analytics.Value.Daily)
        {
            csv.AppendLine(Csv.Row(day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), day.Questions, day.Answered, day.InsufficientEvidence, day.Errors));
        }

        csv.AppendLine();
        csv.AppendLine(Csv.Row("Most cited document", "Citations", "Answers"));
        foreach (CitedDocumentUsageResponse document in analytics.Value.MostCited)
        {
            csv.AppendLine(Csv.Row(document.Title, document.Citations, document.Answers));
        }

        await audit.RecordAsync(AuditActions.AnalyticsExported, AuditOutcome.Success, "Analytics", null,
            new Dictionary<string, string?> { ["from"] = analytics.Value.FromUtc.ToString("O", CultureInfo.InvariantCulture), ["to"] = analytics.Value.ToUtc.ToString("O", CultureInfo.InvariantCulture) },
            cancellationToken: cancellationToken);
        return csv.ToString();
    }
}
