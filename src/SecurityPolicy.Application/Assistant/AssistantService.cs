using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Ai;
using SecurityPolicy.Application.Audit;
using SecurityPolicy.Application.Common;
using SecurityPolicy.Application.Documents;
using SecurityPolicy.Application.Processing;
using SecurityPolicy.Application.Retrieval;
using SecurityPolicy.Contracts.Ai;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Domain.Ai;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Domain.Documents;
using SecurityPolicy.Domain.Processing;

namespace SecurityPolicy.Application.Assistant;

public interface IAssistantService
{
    Task<IReadOnlyList<ConversationSummaryResponse>> ListAsync(CancellationToken cancellationToken);
    Task<Result<ConversationSummaryResponse>> CreateAsync(CreateConversationRequest request, CancellationToken cancellationToken);
    Task<Result<ConversationResponse>> GetAsync(Guid conversationId, CancellationToken cancellationToken);
    Task<Result<ConversationSummaryResponse>> RenameAsync(Guid conversationId, RenameConversationRequest request, CancellationToken cancellationToken);
    Task<Result> DeleteAsync(Guid conversationId, CancellationToken cancellationToken);
    Task<Result<AskQuestionResponse>> AskAsync(Guid conversationId, AskQuestionRequest request, CancellationToken cancellationToken);
    Task<Result> FeedbackAsync(Guid messageId, AnswerFeedbackRequest request, CancellationToken cancellationToken);
    Task<Result<EvidencePreviewResponse>> GetEvidenceAsync(Guid citationId, CancellationToken cancellationToken);

    /// <summary>
    /// Phase 5 (AI evaluation): answers one question for the given subject through exactly the same pipeline as the
    /// assistant (scope, understanding, retrieval, generation, validation) without storing a conversation.
    /// </summary>
    /// <param name="session">Generation session of the caller (evaluation runs keep one profile for the whole run); null: the active profile.</param>
    Task<SingleAnswer> AnswerOnceAsync(string question, AccessSubject subject, CancellationToken cancellationToken, IGenerationSession? session = null);
}

/// <param name="CitedDocumentIds">Documents of the validated citations, in citation order (may repeat).</param>
public sealed record SingleAnswer(AnswerStatus Status, string Content, IReadOnlyList<Guid> CitedDocumentIds, string Model, string EmbeddingSpace,
    string? Provider = null, AiFailureKind? Failure = null);

/// <summary>
/// Limits concurrent generations on the local GPU; waiting requests time out instead of piling up. External (Hybrid AI)
/// generations use a separate, larger pool: they do not occupy the local GPU.
/// </summary>
public sealed class GenerationGate(IOptions<AiOptions> options) : IDisposable
{
    private readonly SemaphoreSlim slots = new(options.Value.Assistant.MaximumConcurrentGenerations, options.Value.Assistant.MaximumConcurrentGenerations);
    private readonly SemaphoreSlim externalSlots = new(options.Value.DeepSeek.MaximumConcurrentRequests, options.Value.DeepSeek.MaximumConcurrentRequests);

    public async Task<IDisposable?> EnterAsync(CancellationToken cancellationToken) =>
        await slots.WaitAsync(TimeSpan.FromSeconds(options.Value.Assistant.QueueTimeoutSeconds), cancellationToken) ? new Release(slots) : null;

    /// <summary>
    /// Enters the pool for the session's profile. With fallback enabled an external session may switch to the local model,
    /// so it also takes the local slot (as it would in Local mode).
    /// </summary>
    public async Task<IDisposable?> EnterAsync(GenerationProfile profile, CancellationToken cancellationToken)
    {
        if (!profile.IsExternal)
        {
            return await EnterAsync(cancellationToken);
        }

        if (!await externalSlots.WaitAsync(TimeSpan.FromSeconds(options.Value.Assistant.QueueTimeoutSeconds), cancellationToken))
        {
            return null;
        }

        var external = new Release(externalSlots);
        if (!profile.FallbackToLocal)
        {
            return external;
        }

        IDisposable? localSlot = await EnterAsync(cancellationToken);
        if (localSlot is null)
        {
            external.Dispose();
            return null;
        }

        return new Both(external, localSlot);
    }

    public void Dispose()
    {
        slots.Dispose();
        externalSlots.Dispose();
    }

    private sealed class Both(IDisposable first, IDisposable second) : IDisposable
    {
        public void Dispose()
        {
            second.Dispose();
            first.Dispose();
        }
    }

    private sealed class Release(SemaphoreSlim slots) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
            {
                slots.Release();
            }
        }
    }
}

/// <summary>
/// The employee assistant. Owner-only conversations; every answer is generated from authorized evidence only,
/// validated server-side, re-authorized before it is stored, and re-authorized again whenever it is displayed.
/// Logs and audit records contain identifiers and metrics only — never questions, answers or document text.
/// </summary>
internal sealed class AssistantService(
    IApplicationDbContext db,
    IAccessSubjectResolver subjects,
    IRetrievalScopeResolver scopes,
    IRetrievalService retrieval,
    IGenerationRouter router,
    IEmbeddingProvider embeddings,
    IQueryUnderstandingService understanding,
    GenerationGate gate,
    IAuditService audit,
    IOptions<AiOptions> options,
    TimeProvider clock,
    ILogger<AssistantService> logger) : IAssistantService
{
    private static readonly JsonSerializerOptions PartsJson = new(JsonSerializerDefaults.Web);

    private sealed record StoredPart(string Text, List<string> Citations, string? Kind = null);

    /// <summary>Stored answer body: validated parts and the earlier answers used as conversation context.</summary>
    private sealed record StoredAnswer(List<StoredPart> Parts, List<Guid>? Context);

    public async Task<IReadOnlyList<ConversationSummaryResponse>> ListAsync(CancellationToken cancellationToken)
    {
        Guid owner = (await subjects.ResolveAsync(cancellationToken)).UserId;
        return await db.Conversations.AsNoTracking().Where(c => c.OwnerUserId == owner).OrderByDescending(c => c.LastActivityAtUtc)
            .Take(options.Value.Assistant.MaximumConversationsPerUser)
            .Select(c => new ConversationSummaryResponse(c.Id, c.Title, c.CreatedAtUtc, c.LastActivityAtUtc, c.MessageCount))
            .ToListAsync(cancellationToken);
    }

    public async Task<Result<ConversationSummaryResponse>> CreateAsync(CreateConversationRequest request, CancellationToken cancellationToken)
    {
        Guid owner = (await subjects.ResolveAsync(cancellationToken)).UserId;
        if (await db.Conversations.CountAsync(c => c.OwnerUserId == owner, cancellationToken) >= options.Value.Assistant.MaximumConversationsPerUser)
        {
            return Errors.Conflict("You have reached the maximum number of conversations. Delete older conversations first.", ErrorCodes.ConversationLimit);
        }

        var conversation = new Conversation(owner, string.IsNullOrWhiteSpace(request.Title) ? "New conversation" : request.Title, clock.GetUtcNow());
        db.Conversations.Add(conversation);
        await db.SaveChangesAsync(cancellationToken);
        return ToSummary(conversation);
    }

    public async Task<Result<ConversationResponse>> GetAsync(Guid conversationId, CancellationToken cancellationToken)
    {
        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        Conversation? conversation = await OwnedAsync(conversationId, subject, cancellationToken);
        if (conversation is null)
        {
            return Errors.NotFound("conversation");
        }

        List<ConversationMessage> messages = await db.ConversationMessages.AsNoTracking().Where(m => m.ConversationId == conversationId)
            .OrderBy(m => m.Sequence).ToListAsync(cancellationToken);
        IReadOnlyList<ConversationMessageResponse> mapped = await MapMessagesAsync(messages, subject, cancellationToken);
        return new ConversationResponse(conversation.Id, conversation.Title, conversation.CreatedAtUtc, conversation.LastActivityAtUtc, mapped);
    }

    public async Task<Result<ConversationSummaryResponse>> RenameAsync(Guid conversationId, RenameConversationRequest request, CancellationToken cancellationToken)
    {
        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        Conversation? conversation = await OwnedAsync(conversationId, subject, cancellationToken, tracked: true);
        if (conversation is null)
        {
            return Errors.NotFound("conversation");
        }

        if (string.IsNullOrWhiteSpace(request.Title) || request.Title.Length > 500)
        {
            return Errors.Validation("Enter a title (at most 120 characters are kept).", nameof(request.Title));
        }

        conversation.Rename(request.Title, clock.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);
        return ToSummary(conversation);
    }

    public async Task<Result> DeleteAsync(Guid conversationId, CancellationToken cancellationToken)
    {
        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        if (await OwnedAsync(conversationId, subject, cancellationToken) is null)
        {
            return Errors.NotFound("conversation");
        }

        // Conversations are the user's own data (not documents): deletion removes messages and citations (cascade).
        await db.Conversations.Where(c => c.Id == conversationId && c.OwnerUserId == subject.UserId).ExecuteDeleteAsync(cancellationToken);
        await audit.RecordAsync(AuditActions.ConversationDeleted, AuditOutcome.Success, "Conversation", conversationId.ToString(),
            cancellationToken: cancellationToken);
        return Result.Success();
    }

    public async Task<Result> FeedbackAsync(Guid messageId, AnswerFeedbackRequest request, CancellationToken cancellationToken)
    {
        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        if (!Enum.TryParse(request.Feedback, true, out AnswerFeedback feedback) || !Enum.IsDefined(feedback) || int.TryParse(request.Feedback, out _))
        {
            return Errors.Validation("Feedback must be Helpful, NotHelpful or None.", nameof(request.Feedback));
        }

        ConversationMessage? message = await (from m in db.ConversationMessages
                                              join c in db.Conversations on m.ConversationId equals c.Id
                                              where m.Id == messageId && c.OwnerUserId == subject.UserId && m.Role == ConversationRole.Assistant
                                              select m).SingleOrDefaultAsync(cancellationToken);
        if (message is null)
        {
            return Errors.NotFound("message");
        }

        message.SetFeedback(feedback);
        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }

    public async Task<SingleAnswer> AnswerOnceAsync(string question, AccessSubject subject, CancellationToken cancellationToken, IGenerationSession? session = null)
    {
        string cleaned = AnswerValidator.Clean(question);
        RetrievalScope scope = await scopes.ResolveAsync(subject, cancellationToken);
        session ??= await router.BeginAsync(null, null, cancellationToken);
        Outcome outcome = await AnswerAsync(cleaned, [], scope, subject, session, cancellationToken);
        return new SingleAnswer(outcome.Status, outcome.Content, [.. outcome.Cited.Select(c => c.Chunk.DocumentId)],
            outcome.Metrics.GenerationModel ?? session.Profile.Model, embeddings.Model.Space, outcome.Metrics.GenerationProvider ?? session.Profile.Provider,
            outcome.Failure);
    }

    public async Task<Result<AskQuestionResponse>> AskAsync(Guid conversationId, AskQuestionRequest request, CancellationToken cancellationToken)
    {
        AiOptions settings = options.Value;
        if (!settings.Enabled)
        {
            return new AppError(ErrorKind.Unavailable, ErrorCodes.AiUnavailable, "The AI assistant is not enabled.");
        }

        string question = AnswerValidator.Clean(request.Question);
        if (question.Length == 0)
        {
            return Errors.Validation("Enter a question.", nameof(request.Question));
        }

        if (question.Length > settings.Assistant.QuestionMaximumLength)
        {
            return Errors.Validation($"Questions can be at most {settings.Assistant.QuestionMaximumLength} characters.", nameof(request.Question));
        }

        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        Conversation? conversation = await OwnedAsync(conversationId, subject, cancellationToken, tracked: true);
        if (conversation is null)
        {
            return Errors.NotFound("conversation");
        }

        // Conversation context: recent turns whose answers are still visible to the caller (every cited source
        // readable now, and no context answer that became hidden). Hidden answers never reach the model again.
        List<ConversationMessage> earlier = await db.ConversationMessages.AsNoTracking().Where(m => m.ConversationId == conversationId)
            .OrderBy(m => m.Sequence).ToListAsync(cancellationToken);
        RetrievalScope scopeNow = await scopes.ResolveAsync(subject, cancellationToken);
        Visibility visibility = await VisibilityAsync(earlier, subject, cancellationToken);
        List<HistoryTurn> history = History(earlier.TakeLast(settings.Assistant.HistoryTurns * 2).ToList(), visibility, scopeNow);

        int sequence = earlier.Count == 0 ? 1 : earlier[^1].Sequence + 1;
        DateTimeOffset now = clock.GetUtcNow();
        ConversationMessage questionMessage = ConversationMessage.Question(conversationId, sequence, question, now);
        db.ConversationMessages.Add(questionMessage);
        if (conversation.MessageCount == 0 && conversation.Title == "New conversation")
        {
            conversation.Rename(question, now);
        }

        // One generation profile for the whole answer (understanding, generation, corrections), captured now.
        IGenerationSession session = await router.BeginAsync(null, null, cancellationToken);
        Outcome outcome = await AnswerAsync(question, history, scopeNow, subject, session, cancellationToken);
        var stored = new StoredAnswer(outcome.Parts.Select(p => new StoredPart(p.Text, p.Citations.ToList(), p.Kind)).ToList(),
            outcome.Context.Count == 0 ? null : outcome.Context.ToList());
        ConversationMessage answer = ConversationMessage.Answer(conversationId, sequence + 1, outcome.Status, outcome.Content,
            stored.Parts.Count == 0 && stored.Context is null ? null : JsonSerializer.Serialize(stored, PartsJson), outcome.Metrics, clock.GetUtcNow());
        db.ConversationMessages.Add(answer);
        int ordinal = 0;
        foreach (EvidenceItem item in outcome.Cited)
        {
            bool verified = outcome.Parts.Any(p => p.SupportVerified && p.Citations.Contains(item.Label));
            db.MessageCitations.Add(new MessageCitation(answer.Id, item.Label, ++ordinal, item.Chunk.Id, item.Chunk.DocumentId,
                item.Chunk.DocumentVersionId, item.Chunk.ResultId, item.Chunk.Generation, item.Chunk.StartOffset, item.Chunk.EndOffset,
                item.Chunk.ContentHash, verified));
        }

        conversation.Touch(2, clock.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);
        AnswerMetrics metrics = outcome.Metrics;
        await audit.RecordAsync(outcome.Status == AnswerStatus.Unavailable ? AuditActions.AssistantFailed : AuditActions.AssistantAnswered,
            outcome.Status == AnswerStatus.Unavailable ? AuditOutcome.Failure : AuditOutcome.Success, "Conversation", conversationId.ToString(),
            new Dictionary<string, string?>
            {
                ["status"] = outcome.Status.ToString(),
                ["intent"] = outcome.Intent,
                ["citations"] = outcome.Cited.Count.ToString(CultureInfo.InvariantCulture),
                ["model"] = metrics.GenerationModel,
                ["provider"] = metrics.GenerationProvider,
                ["fallback"] = metrics.GenerationFallback ? "true" : null,
                ["retrievalMs"] = metrics.RetrievalMilliseconds?.ToString(CultureInfo.InvariantCulture),
                ["understandingMs"] = outcome.UnderstandingMilliseconds?.ToString(CultureInfo.InvariantCulture),
                ["generationMs"] = metrics.GenerationMilliseconds?.ToString(CultureInfo.InvariantCulture),
                ["promptTokens"] = metrics.PromptTokens?.ToString(CultureInfo.InvariantCulture),
                ["completionTokens"] = metrics.CompletionTokens?.ToString(CultureInfo.InvariantCulture),
                ["validationAttempts"] = metrics.ValidationAttempts?.ToString(CultureInfo.InvariantCulture)
            }, cancellationToken: CancellationToken.None);

        List<ConversationMessage> conversationNow = [.. earlier, questionMessage, answer];
        IReadOnlyList<ConversationMessageResponse> mapped = await MapMessagesAsync(conversationNow, subject, cancellationToken,
            only: [questionMessage.Id, answer.Id]);
        return new AskQuestionResponse(conversationId, mapped[0], mapped[1]);
    }

    /// <param name="Context">Earlier answers given to the model as conversation context (hidden together with this one if they become hidden).</param>
    /// <param name="Intent">Coarse intent for audit/metrics (no content).</param>
    /// <param name="Failure">Provider failure that made the answer unavailable (not stored; lets evaluation runs stop on budget exhaustion).</param>
    private sealed record Outcome(AnswerStatus Status, List<ValidatedPart> Parts, string Content, AnswerMetrics Metrics, List<EvidenceItem> Cited,
        IReadOnlyCollection<Guid> Context, string Intent, int? UnderstandingMilliseconds, AiFailureKind? Failure = null);

    private async Task<Outcome> AnswerAsync(string question, List<HistoryTurn> history, RetrievalScope scope, AccessSubject subject,
        IGenerationSession session, CancellationToken cancellationToken)
    {
        AiOptions settings = options.Value;
        string model = session.Profile.Model;
        string space = embeddings.Model.Space;
        Guid[] context = history.Where(h => h.AnswerId is not null).Select(h => h.AnswerId!.Value).ToArray();
        string language = QueryPlanner.Language(question);

        // One slot covers understanding and generation, so a request never waits twice (the local GPU slot, or the
        // external pool in Hybrid mode).
        using IDisposable? slot = await gate.EnterAsync(session.Profile, cancellationToken);
        if (slot is null)
        {
            return Unavailable(Localized(language, "The assistant is busy answering other questions. Try again in a minute.",
                "المساعد مشغول بالإجابة عن أسئلة أخرى. حاول مرة أخرى بعد دقيقة."), null, model, space, context, "busy", provider: session.Profile.Provider);
        }

        QueryUnderstandingResult understood;
        try
        {
            understood = await understanding.UnderstandAsync(question, history, scope, cancellationToken, session);
        }
        catch (AiProviderException exception)
        {
            logger.LogWarning("Query understanding failed ({FailureKind}).", exception.Kind);
            return Unavailable(UnavailableMessage(language, exception.Kind), null, session.Profile.Model, space, context, "unavailable",
                provider: session.Profile.Provider) with
            { Failure = exception.Kind };
        }

        QueryPlan plan = understood.Plan;
        language = plan.AnswerLanguage;
        int understandingMs = (int)understood.Milliseconds;
        string intent = plan.Intent.ToString() + (plan.Task == FollowUpTask.None ? string.Empty : "/" + plan.Task);
        AnswerMetrics Metrics(int? retrievalMs, int? generationMs, int promptTokens, int completionTokens, int attempts) =>
            new(session.Profile.Model, space, retrievalMs, (generationMs ?? 0) + understandingMs, promptTokens + understood.PromptTokens,
                completionTokens + understood.CompletionTokens, attempts, session.Profile.Provider, session.FellBack);

        if (!plan.NeedsDocuments)
        {
            if (plan.Intent == QueryIntent.Ambiguous)
            {
                string clarification = AnswerValidator.SafeMessage(plan.ClarificationQuestion, [], question) ?? Localized(language,
                    "Could you tell me a little more about what you mean, for example which policy, process or system you are asking about?",
                    "هل يمكنك توضيح ما تقصده، مثلًا السياسة أو الإجراء أو النظام الذي تسأل عنه؟");
                return new Outcome(AnswerStatus.ClarificationNeeded, [], clarification, Metrics(null, null, 0, 0, 0), [], context, intent, understandingMs);
            }

            // Greetings, thanks, help and out-of-scope requests: a fixed reply, no retrieval, no document content.
            return new Outcome(AnswerStatus.Conversational, [], ConversationalReplies.For(plan, language, scope.Entries.Count),
                Metrics(null, null, 0, 0, 0), [], context, intent, understandingMs);
        }

        // "Explain that more simply" after a reply that found no evidence: there is nothing to restate, and a new search
        // would answer a different question than the one the user asked before.
        HistoryTurn? last = history.LastOrDefault();
        if (plan.Intent == QueryIntent.FollowUp && plan.Task is FollowUpTask.Elaborate or FollowUpTask.Summarize or FollowUpTask.Translate &&
            last is not null && last.CitedChunkIds is not { Count: > 0 })
        {
            return new Outcome(AnswerStatus.InsufficientEvidence, [], Localized(language,
                "My previous reply did not find supporting information in the documents available to you, so there is nothing to restate. Try asking the question again in other words, or name the document it should come from.",
                "لم يجد ردي السابق معلومات داعمة في المستندات المتاحة لك، لذلك لا يوجد ما أعيد صياغته. جرّب طرح السؤال بكلمات أخرى أو ذكر اسم المستند المقصود."),
                Metrics(null, null, 0, 0, 0), [], context, intent, understandingMs);
        }

        // Publications named by identifier (only documents in the caller's scope are recognized), and standards-series
        // publications that no readable document carries: those are never answered from other documents.
        IReadOnlyList<PublicationMention> requested = PublicationIdentifiers.Find(question, scope);
        IReadOnlyList<string> unavailable = PublicationIdentifiers.FindUnavailable(question, scope);
        if (unavailable.Count > 0 && requested.Count == 0)
        {
            return new Outcome(AnswerStatus.InsufficientEvidence, [], UnavailablePublications(language, unavailable),
                Metrics(null, null, 0, 0, 0), [], context, intent, understandingMs);
        }

        var notes = new List<string>();
        if (unavailable.Count > 0)
        {
            notes.Add(UnavailablePublications(language, unavailable));
        }

        var requestedForPrompt = new List<string>();
        foreach (PublicationMention mention in requested)
        {
            ScopeEntry entry = scope.Entries.First(e => e.DocumentId == mention.DocumentId);
            string held = entry.PublicationIdentifier ?? entry.Title;
            requestedForPrompt.Add(mention.IsOtherRevision
                ? $"{mention.Mention}: the library holds \"{entry.Title}\" ({held}), not revision {mention.RequestedRevision}; answer from {held} and do not describe revision {mention.RequestedRevision}"
                : $"{mention.Mention} = document \"{entry.Title}\" ({held})");
            if (mention.IsOtherRevision)
            {
                notes.Add(Localized(language,
                    $"Note: you asked about {mention.Mention}. The library holds {held}; earlier or other editions are not used for answers, so this answer is based on {held}.",
                    $"ملاحظة: سألت عن {mention.Mention}. تحتوي المكتبة على {held}؛ لا تُستخدم الإصدارات الأخرى في الإجابات، لذلك تستند هذه الإجابة إلى {held}."));
            }
        }

        foreach (string reason in unavailable)
        {
            requestedForPrompt.Add($"{reason}: not available to this user; say so and do not describe its content");
        }

        HistoryTurn? previous = history.LastOrDefault(h => h.AnswerId is not null && h.CitedChunkIds is { Count: > 0 });
        bool usesPrevious = plan.Intent == QueryIntent.FollowUp && plan.Task != FollowUpTask.None && previous is not null;
        var retrievalRequest = new RetrievalRequest(plan.StandaloneQuestion)
        {
            AdditionalQueries = plan.SearchQueries,
            FocusDocumentIds = [.. plan.FocusDocumentIds.Union(requested.Select(r => r.DocumentId))],
            CarriedChunkIds = usesPrevious ? previous!.CitedChunkIds! : [],
            AsksForMetadata = plan.AsksForMetadata,
            Diverse = plan.IsBroad && plan.FocusDocumentIds.Count == 0
        };
        RetrievalOutcome retrieved = await retrieval.RetrieveAsync(retrievalRequest, subject, RetrievalMode.Hybrid, cancellationToken);
        int retrievalMs = (int)retrieved.Timings.Total;
        if (retrieved.Evidence.Count == 0)
        {
            return new Outcome(AnswerStatus.InsufficientEvidence, [], NotFound(language, scope.Entries.Count == 0),
                Metrics(retrievalMs, null, 0, 0, 0), [], context, intent, understandingMs);
        }

        // Titles of the caller's own documents (authorized metadata) let broad questions be answered with an overview.
        List<string> available = QueryPlanner.Titles(plan.StandaloneQuestion, history, scope).Take(40)
            .Select(t => scope.Entries.First(e => e.Title == t) is var entry && SourceKinds.IsExternalFramework(entry, null) ? t + " (external publication)" : t)
            .ToList();
        var task = new AnswerTask(question, plan.StandaloneQuestion, usesPrevious ? plan.Task : FollowUpTask.None, language,
            usesPrevious ? previous!.Answer : null, available, requestedForPrompt);
        // The evidence is ranked; when the request would not fit the model's context window, the lowest-ranked items are
        // left out (never the instructions) instead of refusing to answer. The provider still checks the real token count.
        List<EvidenceItem> evidence = [.. retrieved.Evidence];
        int limit = session.Model.ContextTokens - settings.Generation.MaximumOutputTokens;
        int fixedTokens = TokenBudget.GenerationEstimate(AnswerPrompt.SystemPrompt) + TokenBudget.GenerationEstimate(AnswerPrompt.ResponseSchema);
        string userMessage = AnswerPrompt.UserMessage(task, evidence);
        while (evidence.Count > 1 && fixedTokens + TokenBudget.GenerationEstimate(userMessage) > limit)
        {
            evidence.RemoveAt(evidence.Count - 1);
            userMessage = AnswerPrompt.UserMessage(task, evidence);
        }

        var messages = new List<ChatTurn> { new(ChatRole.User, userMessage) };
        var watch = Stopwatch.StartNew();
        int promptTokens = 0, completionTokens = 0, attempts = 0;
        AnswerValidation? validation = null;
        try
        {
            while (attempts <= settings.Assistant.MaximumCorrectionAttempts)
            {
                attempts++;
                ChatCompletionResult completion = await session.CompleteAsync(
                    new ChatCompletionRequest(AnswerPrompt.SystemPrompt, messages, AnswerPrompt.ResponseSchema, settings.Generation.MaximumOutputTokens,
                        attempts == 1 ? AiOperation.AnswerGeneration : AiOperation.AnswerCorrection),
                    cancellationToken);
                promptTokens += completion.PromptTokens ?? 0;
                completionTokens += completion.CompletionTokens ?? 0;
                validation = completion.Truncated
                    ? new AnswerValidation(false, AnswerStatus.Unavailable, [], null, null, ["The response was cut off; give a shorter answer."])
                    : AnswerValidator.Validate(completion.Content, evidence, question + "\n" + plan.StandaloneQuestion);
                if (validation.IsValid)
                {
                    break;
                }

                logger.LogInformation("Answer validation failed (attempt {Attempt}, {ProblemCount} problems).", attempts, validation.Problems.Count);
                messages.Add(new ChatTurn(ChatRole.Assistant, completion.Content.Length > 2000 ? completion.Content[..2000] : completion.Content));
                messages.Add(new ChatTurn(ChatRole.User, AnswerPrompt.CorrectionMessage(validation.Problems.Take(8).ToList())));
            }
        }
        catch (AiProviderException exception)
        {
            logger.LogWarning("Answer generation failed ({FailureKind}).", exception.Kind);
            return Unavailable(UnavailableMessage(language, exception.Kind), retrievalMs, session.Profile.Model, space, context, intent,
                (int)watch.ElapsedMilliseconds + understandingMs, session.Profile.Provider) with
            { Failure = exception.Kind };
        }

        AnswerMetrics metrics = Metrics(retrievalMs, (int)watch.ElapsedMilliseconds, promptTokens, completionTokens, attempts);
        if (validation is not { IsValid: true })
        {
            // Never show an answer that failed validation and never repair citations on the model's behalf.
            return new Outcome(AnswerStatus.InsufficientEvidence, [], Localized(language,
                "I couldn't produce an answer that I can verify against the documents available to you. Try asking about one specific requirement, or name the policy or section.",
                "تعذر علي تقديم إجابة يمكن التحقق منها من المستندات المتاحة لك. حاول السؤال عن متطلب واحد محدد، أو اذكر اسم السياسة أو القسم."),
                metrics, [], context, intent, understandingMs);
        }

        // Re-authorize just before storing: a permission change during generation removes those sources.
        RetrievalScope current = await scopes.ResolveAsync(subject, cancellationToken);
        Dictionary<string, EvidenceItem> byLabel = evidence.ToDictionary(e => e.Label);
        var parts = validation.Parts.Select(p => p with { Citations = p.Citations.Where(l => current.Contains(byLabel[l].Chunk.ResultId)).ToList() }).ToList();
        if (validation.Parts.Any(p => p.Citations.Count > 0) && parts.All(p => p.Citations.Count == 0))
        {
            return new Outcome(AnswerStatus.InsufficientEvidence, [], NotFound(language, false), metrics, [], context, intent, understandingMs);
        }

        parts = parts.Where(p => p.Citations.Count > 0 || p.Kind == AnswerPartKinds.Heading || !AnswerValidator.IsMaterial(AnswerValidator.Plain(p.Text))).ToList();
        parts = DropDanglingHeadings(parts);
        List<EvidenceItem> cited = parts.SelectMany(p => p.Citations).Distinct().Select(l => byLabel[l]).ToList();
        (AnswerStatus status, string content) = validation.Status switch
        {
            AnswerStatus.ClarificationNeeded => (AnswerStatus.ClarificationNeeded, validation.Clarification ?? Render(parts)),
            AnswerStatus.InsufficientEvidence when parts.All(p => p.Citations.Count == 0) =>
                (AnswerStatus.InsufficientEvidence, validation.Explanation ?? NotFound(language, false)),
            _ => (validation.Status, Render(parts))
        };
        if (status is AnswerStatus.ClarificationNeeded or AnswerStatus.InsufficientEvidence && cited.Count == 0)
        {
            parts = [];
        }

        // Server notes (fixed texts, never model output) about requested publications: an edition other than the one
        // held, or a publication that is not available. They come first so the answer is read in their light.
        if (notes.Count > 0)
        {
            if (parts.Count > 0)
            {
                parts.InsertRange(0, notes.Select(n => new ValidatedPart(n, [], false, AnswerPartKinds.Paragraph)));
                content = Render(parts);
            }
            else
            {
                content = string.Join(" ", notes) + " " + content;
            }
        }

        return new Outcome(status, parts, content, metrics, cited, context, intent, understandingMs);
    }

    private static string UnavailablePublications(string language, IReadOnlyList<string> publications)
    {
        string names = string.Join(", ", publications.Take(3).Select(p => "“" + p + "”"));
        return Localized(language,
            $"No document identified as {names} is available to you, so I can't answer from that publication. If it should be in the library, an administrator can add it and record its publication identifier.",
            $"لا يتوفر لك مستند معرَّف باسم {names}، لذلك لا يمكنني الإجابة من هذا المنشور. إذا كان ينبغي أن يكون ضمن المكتبة، يمكن للمسؤول إضافته وتسجيل معرّف المنشور.");
    }

    private static List<ValidatedPart> DropDanglingHeadings(List<ValidatedPart> parts)
    {
        var kept = new List<ValidatedPart>(parts.Count);
        for (int i = 0; i < parts.Count; i++)
        {
            bool heading = parts[i].Kind == AnswerPartKinds.Heading;
            if (heading && (i + 1 == parts.Count || parts[i + 1].Kind == AnswerPartKinds.Heading))
            {
                continue; // a heading with nothing under it (its content was removed)
            }

            kept.Add(parts[i]);
        }

        return kept;
    }

    private static string UnavailableMessage(string language, AiFailureKind kind) => kind switch
    {
        AiFailureKind.ContextOverflow => Localized(language, "The question needs more context than the assistant can process. Ask a narrower question.",
            "يحتاج السؤال إلى سياق أكبر مما يستطيع المساعد معالجته. اطرح سؤالًا أكثر تحديدًا."),
        AiFailureKind.BudgetExhausted or AiFailureKind.InsufficientBalance => Localized(language,
            "The AI assistant has reached its usage limit for the external AI service. Please contact your administrator.",
            "وصل المساعد إلى حد الاستخدام المسموح لخدمة الذكاء الاصطناعي الخارجية. يرجى التواصل مع المسؤول."),
        _ => Localized(language, "The AI service is currently unavailable. Try again later.", "خدمة الذكاء الاصطناعي غير متاحة حاليًا. حاول مرة أخرى لاحقًا.")
    };

    private static string NotFound(string language, bool noDocuments) => noDocuments
        ? Localized(language, "There are no documents available to you yet, so I can't answer questions about them.",
            "لا توجد مستندات متاحة لك حتى الآن، لذلك لا يمكنني الإجابة عن أسئلة حولها.")
        : Localized(language, "I couldn't find this in the documents available to you. If you think a policy covers it, try naming the policy or describing the topic in other words.",
            "لم أجد هذا في المستندات المتاحة لك. إذا كنت تعتقد أن سياسة ما تغطيه، فجرّب ذكر اسم السياسة أو وصف الموضوع بكلمات أخرى.");

    private static Outcome Unavailable(string message, int? retrievalMs, string model, string space, IReadOnlyCollection<Guid> context, string intent,
        int? generationMs = null, string? provider = null) =>
        new(AnswerStatus.Unavailable, [], message, new AnswerMetrics(model, space, retrievalMs, generationMs, null, null, 0, provider), [], context, intent, null);

    /// <summary>Plain-text form of the answer (copy, history context): one block per line, list markers, citation labels.</summary>
    public static string Render(IEnumerable<ValidatedPart> parts)
    {
        var builder = new StringBuilder();
        int number = 0;
        foreach (ValidatedPart part in parts)
        {
            if (builder.Length > 0)
            {
                builder.Append('\n');
            }

            number = part.Kind == AnswerPartKinds.Numbered ? number + 1 : 0;
            builder.Append(part.Kind switch
            {
                AnswerPartKinds.Bullet => "- ",
                AnswerPartKinds.Numbered => number.ToString(CultureInfo.InvariantCulture) + ". ",
                _ => string.Empty
            });
            builder.Append(AnswerValidator.Plain(part.Text));
            foreach (string label in part.Citations)
            {
                builder.Append(" [").Append(label).Append(']');
            }
        }

        return builder.ToString();
    }

    private static string Localized(string language, string english, string arabic) => language == "ar" ? arabic : english;

    /// <summary>Which assistant answers the caller can see now, and their citations (resolved for the caller).</summary>
    private sealed record Visibility(HashSet<Guid> Hidden, Dictionary<Guid, List<MessageCitation>> Citations, Dictionary<Guid, CitationResponse> Resolved,
        Dictionary<Guid, StoredAnswer?> Bodies);

    /// <summary>
    /// An answer is hidden when one of its sources is no longer readable by the caller, or when an earlier answer it
    /// used as conversation context is hidden (its text may carry that content). Evaluated in order, so it is transitive.
    /// </summary>
    private async Task<Visibility> VisibilityAsync(IReadOnlyList<ConversationMessage> conversation, AccessSubject subject, CancellationToken cancellationToken)
    {
        Guid[] answerIds = conversation.Where(m => m.Role == ConversationRole.Assistant).Select(m => m.Id).ToArray();
        List<MessageCitation> citations = answerIds.Length == 0 ? [] : await db.MessageCitations.AsNoTracking().Where(c => answerIds.Contains(c.MessageId))
            .OrderBy(c => c.Ordinal).ToListAsync(cancellationToken);
        Dictionary<Guid, CitationResponse> resolved = await ResolveCitationsAsync(citations, subject, cancellationToken);
        var byMessage = citations.GroupBy(c => c.MessageId).ToDictionary(g => g.Key, g => g.ToList());
        var bodies = new Dictionary<Guid, StoredAnswer?>();
        var hidden = new HashSet<Guid>();
        foreach (ConversationMessage m in conversation.Where(m => m.Role == ConversationRole.Assistant).OrderBy(m => m.Sequence))
        {
            StoredAnswer? body = ReadBody(m.PartsJson);
            bodies[m.Id] = body;
            bool sourceRemoved = byMessage.GetValueOrDefault(m.Id, []).Any(c => resolved[c.Id] is { Available: false, UnavailableReason: CitationUnavailable.AccessRemoved });
            if (sourceRemoved || (body?.Context ?? []).Any(hidden.Contains))
            {
                hidden.Add(m.Id);
            }
        }

        return new Visibility(hidden, byMessage, resolved, bodies);
    }

    private static StoredAnswer? ReadBody(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        // Phase 4 stored a bare array of parts; the refinement stores { parts, context }.
        return json.TrimStart().StartsWith('[')
            ? new StoredAnswer(JsonSerializer.Deserialize<List<StoredPart>>(json, PartsJson) ?? [], null)
            : JsonSerializer.Deserialize<StoredAnswer>(json, PartsJson);
    }

    private static List<HistoryTurn> History(List<ConversationMessage> recent, Visibility visibility, RetrievalScope scope)
    {
        var turns = new List<HistoryTurn>();
        for (int i = 0; i < recent.Count; i++)
        {
            if (recent[i].Role != ConversationRole.User)
            {
                continue;
            }

            ConversationMessage? answer = i + 1 < recent.Count && recent[i + 1].Role == ConversationRole.Assistant ? recent[i + 1] : null;
            List<MessageCitation> cited = answer is null ? [] : visibility.Citations.GetValueOrDefault(answer.Id, []);
            // An earlier answer is context only while it is visible and every source it cited is still in the caller's scope.
            bool usable = answer is { Status: not (AnswerStatus.Unavailable or AnswerStatus.Rejected) } && !visibility.Hidden.Contains(answer.Id) &&
                cited.All(c => scope.Contains(c.ResultId));
            string? text = usable ? Truncate(ContextText(answer!, visibility.Bodies.GetValueOrDefault(answer!.Id)), 1200) : null;
            turns.Add(new HistoryTurn(Truncate(recent[i].Content, 500), text, usable ? answer!.Id : null,
                usable && answer!.Status is AnswerStatus.Answered or AnswerStatus.Conflict ? cited.Select(c => c.ChunkId).ToList() : null));
        }

        return turns;
    }

    private static string ContextText(ConversationMessage answer, StoredAnswer? body) =>
        body is { Parts.Count: > 0 } ? Render(body.Parts.Select(p => new ValidatedPart(p.Text, p.Citations, false, p.Kind ?? AnswerPartKinds.Paragraph))) : answer.Content;

    private Task<IReadOnlyList<ConversationMessageResponse>> MapMessagesAsync(IReadOnlyList<ConversationMessage> messages, AccessSubject subject,
        CancellationToken cancellationToken) => MapMessagesAsync(messages, subject, cancellationToken, null);

    /// <param name="messages">The whole conversation (needed to evaluate context visibility).</param>
    /// <param name="only">When set, only these messages are returned (in conversation order).</param>
    private async Task<IReadOnlyList<ConversationMessageResponse>> MapMessagesAsync(IReadOnlyList<ConversationMessage> messages, AccessSubject subject,
        CancellationToken cancellationToken, IReadOnlyCollection<Guid>? only)
    {
        Visibility visibility = await VisibilityAsync(messages, subject, cancellationToken);
        // Answers stored before the hybrid AI enhancement have no provider: they were generated by the local provider.
        string localProvider = options.Value.Generation.Provider;
        var mapped = new List<ConversationMessageResponse>(messages.Count);
        foreach (ConversationMessage m in messages.Where(m => only is null || only.Contains(m.Id)))
        {
            if (m.Role == ConversationRole.User)
            {
                mapped.Add(new ConversationMessageResponse(m.Id, m.Sequence, "User", null, m.Content, [], [], false, null, "None", m.CreatedAtUtc, false));
                continue;
            }

            List<CitationResponse> own = visibility.Citations.GetValueOrDefault(m.Id, []).Select(c => visibility.Resolved[c.Id]).ToList();
            // An answer that relied on a source the user can no longer read is hidden entirely: its text was derived from it.
            bool hidden = visibility.Hidden.Contains(m.Id);
            StoredAnswer? body = visibility.Bodies.GetValueOrDefault(m.Id);
            List<AnswerPartResponse> parts = hidden || body is null
                ? []
                : body.Parts.Select(p => new AnswerPartResponse(p.Text, p.Citations, p.Kind ?? AnswerPartKinds.Paragraph)).ToList();
            mapped.Add(new ConversationMessageResponse(m.Id, m.Sequence, "Assistant", m.Status?.ToString(),
                hidden ? string.Empty : m.Content, parts, hidden ? [] : own, hidden,
                hidden ? "This answer is hidden because it relied on a document you can no longer access." : null,
                m.Feedback.ToString(), m.CreatedAtUtc, (m.GenerationProvider ?? localProvider) == AiOptions.TestProvider && m.GenerationModel is not null,
                hidden || m.GenerationModel is null || m.Status is AnswerStatus.Unavailable or AnswerStatus.Rejected
                    ? null
                    : GenerationLabels.For(m.GenerationProvider ?? localProvider, m.GenerationModel, m.GenerationFallback)));
        }

        return mapped;
    }


    private static class CitationUnavailable
    {
        public const string AccessRemoved = "This source is no longer available to you.";
    }

    private async Task<Dictionary<Guid, CitationResponse>> ResolveCitationsAsync(List<MessageCitation> citations, AccessSubject subject,
        CancellationToken cancellationToken)
    {
        var resolved = new Dictionary<Guid, CitationResponse>();
        if (citations.Count == 0)
        {
            return resolved;
        }

        Guid[] documentIds = citations.Select(c => c.DocumentId).Distinct().ToArray();
        // The access policy is evaluated for every document on every display (permission changes apply immediately).
        HashSet<Guid> readable = (await DocumentAccessPolicy.FilterReadable(db.Documents.AsNoTracking(), subject)
            .Where(d => documentIds.Contains(d.Id) && d.Status == DocumentStatus.Active).Select(d => d.Id).ToListAsync(cancellationToken)).ToHashSet();
        Guid[] chunkIds = citations.Where(c => readable.Contains(c.DocumentId)).Select(c => c.ChunkId).Distinct().ToArray();
        var chunks = await (from c in db.DocumentChunks.AsNoTracking()
                            join v in db.DocumentVersions.AsNoTracking() on c.DocumentVersionId equals v.Id
                            join d in db.Documents.AsNoTracking() on c.DocumentId equals d.Id
                            join r in db.ProcessingResults.AsNoTracking() on c.ResultId equals r.Id
                            where chunkIds.Contains(c.Id)
                            select new
                            {
                                c.Id,
                                c.SectionHeading,
                                c.HeadingPath,
                                c.StartPage,
                                c.EndPage,
                                c.FirstParagraphIndex,
                                c.LastParagraphIndex,
                                c.Structure,
                                d.Title,
                                v.VersionNumber,
                                IsCurrent = d.CurrentVersionId == v.Id && r.IsActive,
                                r.DeclaredVersion,
                                r.DeclaredIdentifier,
                                d.PublicationIdentifier,
                                c.OcrConfidence
                            }).ToDictionaryAsync(c => c.Id, cancellationToken);
        foreach (MessageCitation citation in citations)
        {
            if (!readable.Contains(citation.DocumentId) || !chunks.TryGetValue(citation.ChunkId, out var chunk))
            {
                resolved[citation.Id] = new CitationResponse(citation.Id, citation.Label, false, CitationUnavailable.AccessRemoved, null, null, null,
                    null, null, null, null, null, null, false, citation.SupportVerified);
                continue;
            }

            resolved[citation.Id] = new CitationResponse(citation.Id, citation.Label, true, null, citation.DocumentId, chunk.Title, chunk.VersionNumber,
                chunk.DeclaredVersion, chunk.DeclaredIdentifier,
                CitationFormatter.SourceReference(chunk.StartPage, chunk.EndPage, chunk.SectionHeading, chunk.FirstParagraphIndex, chunk.LastParagraphIndex, chunk.Structure),
                chunk.HeadingPath.Length == 0 ? null : string.Join(" > ", chunk.HeadingPath), chunk.StartPage, chunk.EndPage, chunk.IsCurrent,
                citation.SupportVerified, chunk.PublicationIdentifier, chunk.OcrConfidence is not null, chunk.OcrConfidence);
        }

        return resolved;
    }

    public async Task<Result<EvidencePreviewResponse>> GetEvidenceAsync(Guid citationId, CancellationToken cancellationToken)
    {
        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        MessageCitation? citation = await (from c in db.MessageCitations.AsNoTracking()
                                           join m in db.ConversationMessages.AsNoTracking() on c.MessageId equals m.Id
                                           join conv in db.Conversations.AsNoTracking() on m.ConversationId equals conv.Id
                                           where c.Id == citationId && conv.OwnerUserId == subject.UserId
                                           select c).SingleOrDefaultAsync(cancellationToken);
        if (citation is null)
        {
            return Errors.NotFound("source");
        }

        Document? document = await db.Documents.AsNoTracking().Include(d => d.Permissions).Include(d => d.Category)
            .SingleOrDefaultAsync(d => d.Id == citation.DocumentId, cancellationToken);
        DocumentAccessLevel level = document is null ? DocumentAccessLevel.None : DocumentAccessPolicy.Evaluate(document, document.Permissions, subject);
        if (document is null || level == DocumentAccessLevel.None || document.Status != DocumentStatus.Active)
        {
            if (document is not null)
            {
                await audit.RecordAsync(AuditActions.DocumentAccessDenied, AuditOutcome.Denied, "Document", document.Id.ToString(),
                    new Dictionary<string, string?> { ["operation"] = "assistant.evidence" }, cancellationToken: cancellationToken);
            }

            return Errors.NotFound("source");
        }

        DocumentChunk? chunk = await db.DocumentChunks.AsNoTracking().SingleOrDefaultAsync(c => c.Id == citation.ChunkId, cancellationToken);
        DocumentVersion? version = await db.DocumentVersions.AsNoTracking().SingleOrDefaultAsync(v => v.Id == citation.DocumentVersionId, cancellationToken);
        DocumentProcessingResult? result = await db.ProcessingResults.AsNoTracking().SingleOrDefaultAsync(r => r.Id == citation.ResultId, cancellationToken);
        if (chunk is null || version is null || result is null || chunk.DocumentId != document.Id || chunk.ResultId != citation.ResultId)
        {
            return Errors.NotFound("source");
        }

        // The excerpt is exactly the stored chunk text; it is verified against the hash and offsets recorded with the answer.
        bool verified = chunk.ContentHash == citation.ContentHash && EmbeddingInput.Hash(chunk.Text) == chunk.ContentHash &&
            chunk.StartOffset == citation.StartOffset && chunk.EndOffset == citation.EndOffset && chunk.Text.Length == chunk.EndOffset - chunk.StartOffset;
        return new EvidencePreviewResponse(citation.Id, citation.Label, document.Id, document.Title, document.Category?.Name, version.VersionNumber,
            document.CurrentVersionId == version.Id && result.IsActive, result.DeclaredIdentifier, result.DeclaredVersion,
            ProcessingJobs.FileType(version.ContentType),
            CitationFormatter.SourceReference(chunk.StartPage, chunk.EndPage, chunk.SectionHeading, chunk.FirstParagraphIndex, chunk.LastParagraphIndex, chunk.Structure),
            chunk.HeadingPath.Length == 0 ? null : string.Join(" > ", chunk.HeadingPath), chunk.StartPage, chunk.EndPage,
            chunk.FirstParagraphIndex, chunk.LastParagraphIndex, verified ? chunk.Text : string.Empty, verified, level >= DocumentAccessLevel.Download,
            version.Id, document.PublicationIdentifier, chunk.OcrConfidence is not null, chunk.OcrConfidence);
    }

    private async Task<Conversation?> OwnedAsync(Guid conversationId, AccessSubject subject, CancellationToken cancellationToken, bool tracked = false)
    {
        IQueryable<Conversation> query = tracked ? db.Conversations : db.Conversations.AsNoTracking();
        Conversation? conversation = await query.SingleOrDefaultAsync(c => c.Id == conversationId, cancellationToken);
        if (conversation is not null && conversation.OwnerUserId != subject.UserId)
        {
            // Another user's conversation is indistinguishable from a missing one; the attempt is audited.
            await audit.RecordAsync(AuditActions.ConversationAccessDenied, AuditOutcome.Denied, "Conversation", conversationId.ToString(),
                cancellationToken: cancellationToken);
            return null;
        }

        return conversation;
    }

    private static ConversationSummaryResponse ToSummary(Conversation c) => new(c.Id, c.Title, c.CreatedAtUtc, c.LastActivityAtUtc, c.MessageCount);

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}

/// <summary>
/// Deterministic follow-up heuristic, used only when query understanding is disabled or fails: a short or referential
/// question is searched together with the previous question.
/// </summary>
public static class FollowUp
{
    private static readonly string[] Referential = ["it", "this", "that", "these", "those", "they", "them", "its", "above", "same", "هذا", "هذه", "ذلك", "تلك", "هو", "هي", "ذلك؟"];

    public static string RetrievalQuery(string question, string? previousQuestion)
    {
        if (string.IsNullOrWhiteSpace(previousQuestion))
        {
            return question;
        }

        IReadOnlyList<string> words = QueryAnalyzer.SearchTerms(question);
        bool referential = words.Any(w => Referential.Contains(w, StringComparer.OrdinalIgnoreCase));
        bool hasOwnIdentifier = QueryAnalyzer.Analyze(question).Identifiers.Count > 0;
        return !hasOwnIdentifier && (words.Count <= 6 || referential) ? previousQuestion + "\n" + question : question;
    }
}
