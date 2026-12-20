using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Audit;
using SecurityPolicy.Application.Common;
using SecurityPolicy.Application.Documents;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Evaluation;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Domain.Documents;
using SecurityPolicy.Domain.Evaluation;

namespace SecurityPolicy.Application.Evaluation;

public interface IEvaluationService
{
    Task<Result<IReadOnlyList<EvaluationDatasetSummaryResponse>>> ListDatasetsAsync(CancellationToken cancellationToken);
    Task<Result<EvaluationDatasetResponse>> GetDatasetAsync(Guid id, CancellationToken cancellationToken);
    Task<Result<EvaluationDatasetResponse>> CreateDatasetAsync(CreateEvaluationDatasetRequest request, CancellationToken cancellationToken);
    Task<Result<PagedResponse<EvaluationRunResponse>>> ListRunsAsync(int? page, int? pageSize, CancellationToken cancellationToken);
    Task<Result<EvaluationRunResponse>> GetRunAsync(Guid id, CancellationToken cancellationToken);
    Task<Result<EvaluationRunResponse>> StartRunAsync(StartEvaluationRunRequest request, CancellationToken cancellationToken);

    /// <summary>Hybrid AI: conservative cost estimate for running a dataset with a provider (nothing is sent).</summary>
    Task<Result<EvaluationCostEstimateResponse>> EstimateRunAsync(Guid datasetId, string? generationProvider, bool? thinkingEnabled, CancellationToken cancellationToken);
    Task<Result<EvaluationRunResponse>> CancelRunAsync(Guid id, CancellationToken cancellationToken);
    Task<Result<PagedResponse<EvaluationResultResponse>>> ListResultsAsync(Guid runId, string? verdict, string? review, int? page, int? pageSize, CancellationToken cancellationToken);
    Task<Result<EvaluationResultResponse>> ReviewAsync(Guid resultId, ReviewEvaluationResultRequest request, CancellationToken cancellationToken);
    Task<Result<EvaluationComparisonResponse>> CompareAsync(Guid baselineId, Guid candidateId, CancellationToken cancellationToken);
    Task<Result<string>> ExportResultsCsvAsync(Guid runId, CancellationToken cancellationToken);
}

/// <summary>
/// Phase 5 AI evaluation (administrators only — every method re-checks the role). Datasets are versioned and locked
/// once run; tuning, regression and acceptance datasets may not share questions (contamination check). Automated
/// results come from deterministic rules; human reviews are stored separately and never overwrite them.
/// </summary>
internal sealed class EvaluationService(
    IApplicationDbContext db,
    IAccessSubjectResolver subjects,
    IAuditService audit,
    IEvaluationSignal signal,
    Ai.IAiRuntimeSettings runtime,
    Ai.IAiUsageLedger ledger,
    Microsoft.Extensions.Options.IOptions<Ai.AiOptions> aiOptions,
    TimeProvider clock) : IEvaluationService
{
    public const int MaximumQueuedRuns = 3;

    public async Task<Result<IReadOnlyList<EvaluationDatasetSummaryResponse>>> ListDatasetsAsync(CancellationToken cancellationToken)
    {
        if (await DenyAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        List<EvaluationDataset> datasets = await db.EvaluationDatasets.AsNoTracking().OrderBy(d => d.Name).ThenByDescending(d => d.Version)
            .ToListAsync(cancellationToken);
        return (await SummariesAsync(datasets, cancellationToken)).ToList();
    }

    public async Task<Result<EvaluationDatasetResponse>> GetDatasetAsync(Guid id, CancellationToken cancellationToken)
    {
        if (await DenyAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        EvaluationDataset? dataset = await db.EvaluationDatasets.AsNoTracking().Include(d => d.Cases).SingleOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (dataset is null)
        {
            return Errors.NotFound("dataset");
        }

        Dictionary<Guid, (string Title, bool Active)> titles = await TitlesAsync(dataset.Cases.SelectMany(c => c.ExpectedDocumentIds), cancellationToken);
        return new EvaluationDatasetResponse((await SummariesAsync([dataset], cancellationToken))[0],
            dataset.Cases.OrderBy(c => c.Ordinal).Select(c => new EvaluationCaseResponse(c.Id, c.Ordinal, c.Question, c.Expected.ToString(),
                Docs(c.ExpectedDocumentIds, titles), c.RequiredTerms, c.ForbiddenTerms, c.Category, c.Language, c.Notes)).ToList());
    }

    public async Task<Result<EvaluationDatasetResponse>> CreateDatasetAsync(CreateEvaluationDatasetRequest request, CancellationToken cancellationToken)
    {
        if (await DenyAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        if (!Enum.TryParse(request.Purpose, ignoreCase: true, out EvaluationPurpose purpose) || !Enum.IsDefined(purpose) ||
            int.TryParse(request.Purpose, out _))
        {
            return Errors.Validation("Choose Tuning, Regression or Acceptance.", nameof(request.Purpose));
        }

        if (request.Cases is not { Count: > 0 and <= 500 })
        {
            return Errors.Validation("A dataset needs between 1 and 500 questions.", nameof(request.Cases));
        }

        int version = 1;
        string name = (request.Name ?? string.Empty).Trim();
        if (request.DerivedFromId is { } parentId)
        {
            EvaluationDataset? parent = await db.EvaluationDatasets.AsNoTracking().SingleOrDefaultAsync(d => d.Id == parentId, cancellationToken);
            if (parent is null)
            {
                return Errors.Validation("The dataset to create a new version of was not found.", nameof(request.DerivedFromId));
            }

            if (parent.Purpose != purpose)
            {
                return Errors.Validation("A new version keeps the purpose of the dataset it is based on.", nameof(request.Purpose));
            }

            name = parent.Name;
            version = await db.EvaluationDatasets.Where(d => d.Name == parent.Name).MaxAsync(d => d.Version, cancellationToken) + 1;
        }
        else if (await db.EvaluationDatasets.AnyAsync(d => d.Name == name, cancellationToken))
        {
            return Errors.Validation("A dataset with this name exists. Create a new version of it instead.", nameof(request.Name));
        }

        // Expected documents: id, publication identifier, alternative identifier or exact title — active documents only.
        var documents = await db.Documents.AsNoTracking().Select(d => new { d.Id, d.Title, d.PublicationIdentifier, d.AlternativeIdentifiers, d.Status })
            .ToListAsync(cancellationToken);
        Guid? Resolve(string reference)
        {
            string r = reference.Trim();
            var match = Guid.TryParse(r, out Guid id) ? documents.FirstOrDefault(d => d.Id == id)
                : documents.FirstOrDefault(d => string.Equals(d.PublicationIdentifier, r, StringComparison.OrdinalIgnoreCase))
                  ?? documents.FirstOrDefault(d => d.AlternativeIdentifiers.Any(a => string.Equals(a, r, StringComparison.OrdinalIgnoreCase)))
                  ?? documents.FirstOrDefault(d => string.Equals(d.Title, r, StringComparison.OrdinalIgnoreCase));
            return match is { Status: DocumentStatus.Active } ? match.Id : null;
        }

        var unresolved = new List<string>();
        var dataset = new EvaluationDataset(name, request.Description, purpose, version, request.DerivedFromId, subject.UserId, clock.GetUtcNow());
        try
        {
            int ordinal = 0;
            foreach (EvaluationCaseInput input in request.Cases)
            {
                if (!Enum.TryParse(input.Expected, ignoreCase: true, out ExpectedOutcome expected) || !Enum.IsDefined(expected) || int.TryParse(input.Expected, out _))
                {
                    return Errors.Validation($"Question {ordinal + 1}: the expectation must be Answer or InsufficientEvidence.", "Cases");
                }

                var ids = new List<Guid>();
                foreach (string reference in input.ExpectedDocuments ?? [])
                {
                    if (Resolve(reference) is { } id)
                    {
                        ids.Add(id);
                    }
                    else
                    {
                        unresolved.Add(reference.Length > 80 ? reference[..80] : reference);
                    }
                }

                dataset.AddCase(++ordinal, input.Question, expected, ids, input.RequiredTerms ?? [], input.ForbiddenTerms ?? [],
                    input.Category, input.Language, input.Notes);
            }
        }
        catch (ArgumentException exception)
        {
            return Errors.Validation(exception.Message.Split(" (Parameter")[0], "Cases");
        }

        if (unresolved.Count > 0)
        {
            return Errors.Validation($"These expected documents were not found among active documents: {string.Join("; ", unresolved.Distinct().Take(5))}" +
                (unresolved.Distinct().Count() > 5 ? " …" : "."), "Cases");
        }

        // Contamination: a question may not appear in datasets of a different purpose (tuning data must never be
        // used to judge acceptance or regression).
        var normalized = dataset.Cases.Select(c => EvaluationScoring.NormalizeQuestion(c.Question)).ToHashSet();
        var others = await (from c in db.EvaluationCases.AsNoTracking()
                            join d in db.EvaluationDatasets.AsNoTracking() on c.DatasetId equals d.Id
                            where d.Purpose != purpose
                            select new { c.Question, d.Purpose }).ToListAsync(cancellationToken);
        var clashes = others.Where(o => normalized.Contains(EvaluationScoring.NormalizeQuestion(o.Question))).ToList();
        if (clashes.Count > 0)
        {
            return Errors.Conflict($"{clashes.Count} question(s) already appear in {string.Join(" and ", clashes.Select(c => c.Purpose.ToString().ToLowerInvariant()).Distinct())} " +
                "datasets. Tuning, regression and acceptance questions must be kept separate.", ErrorCodes.DatasetContamination);
        }

        db.EvaluationDatasets.Add(dataset);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (db.IsUniqueViolation(exception))
        {
            return Errors.Conflict("A dataset with this name and version was created at the same time. Reload and try again.");
        }

        await audit.RecordAsync(AuditActions.EvaluationDatasetCreated, AuditOutcome.Success, "EvaluationDataset", dataset.Id.ToString(),
            new Dictionary<string, string?>
            {
                ["name"] = dataset.Name,
                ["version"] = dataset.Version.ToString(CultureInfo.InvariantCulture),
                ["purpose"] = dataset.Purpose.ToString(),
                ["cases"] = dataset.Cases.Count.ToString(CultureInfo.InvariantCulture)
            }, cancellationToken: cancellationToken);
        return await GetDatasetAsync(dataset.Id, cancellationToken);
    }

    public async Task<Result<PagedResponse<EvaluationRunResponse>>> ListRunsAsync(int? page, int? pageSize, CancellationToken cancellationToken)
    {
        if (await DenyAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        (int p, int size) = Paging.Normalize(page, pageSize);
        int total = await db.EvaluationRuns.CountAsync(cancellationToken);
        List<EvaluationRun> runs = await db.EvaluationRuns.AsNoTracking().OrderByDescending(r => r.CreatedAtUtc)
            .Skip((p - 1) * size).Take(size).ToListAsync(cancellationToken);
        return new PagedResponse<EvaluationRunResponse>(await MapRunsAsync(runs, withMetrics: true, cancellationToken), p, size, total);
    }

    public async Task<Result<EvaluationRunResponse>> GetRunAsync(Guid id, CancellationToken cancellationToken)
    {
        if (await DenyAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        EvaluationRun? run = await db.EvaluationRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, cancellationToken);
        return run is null ? Errors.NotFound("evaluation run") : (await MapRunsAsync([run], withMetrics: true, cancellationToken))[0];
    }

    public async Task<Result<EvaluationRunResponse>> StartRunAsync(StartEvaluationRunRequest request, CancellationToken cancellationToken)
    {
        if (await DenyAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        EvaluationDataset? dataset = await db.EvaluationDatasets.Include(d => d.Cases).SingleOrDefaultAsync(d => d.Id == request.DatasetId, cancellationToken);
        if (dataset is null)
        {
            return Errors.Validation("Choose an existing dataset.", nameof(request.DatasetId));
        }

        if (await db.EvaluationRuns.CountAsync(r => r.Status == EvaluationRunStatus.Pending || r.Status == EvaluationRunStatus.Running, cancellationToken) >= MaximumQueuedRuns)
        {
            return Errors.Conflict($"At most {MaximumQueuedRuns} evaluation runs can be queued or running. Wait for one to finish or cancel it.", ErrorCodes.EvaluationState);
        }

        // Hybrid AI: the generation profile is captured now and used for the whole run, whatever the global setting is later.
        Result<(Ai.GenerationProfile Profile, EvaluationCostEstimateResponse Estimate)> resolved =
            await ResolveAsync(dataset.Cases.Count, request.GenerationProvider, request.ThinkingEnabled, cancellationToken);
        if (!resolved.Succeeded)
        {
            return resolved.Error!;
        }

        (Ai.GenerationProfile profile, EvaluationCostEstimateResponse estimate) = resolved.Value;
        if (profile.IsExternal)
        {
            if (!estimate.ApiKeyConfigured)
            {
                return Errors.Validation("The DeepSeek API key is not configured on the server, so a DeepSeek run cannot start.", nameof(request.GenerationProvider));
            }

            if (!estimate.WithinBudget)
            {
                return Errors.Conflict(string.Create(CultureInfo.InvariantCulture,
                    $"The estimated maximum cost ({estimate.MaximumCostUsd:0.0000} USD) exceeds the remaining application budget ({estimate.RemainingBudgetUsd:0.0000} USD). Use a smaller dataset or raise the spending limit."), ErrorCodes.AiBudgetExhausted);
            }

            if (!request.ConfirmEstimatedCost)
            {
                return Errors.Conflict(string.Create(CultureInfo.InvariantCulture,
                    $"This run uses the paid external provider (estimated at most {estimate.MaximumCostUsd:0.0000} USD). Confirm the estimate to start it."),
                    ErrorCodes.CostConfirmationRequired);
            }
        }

        EvaluationRun run;
        try
        {
            run = new EvaluationRun(dataset.Id, request.Label, dataset.Cases.Count, subject.UserId, clock.GetUtcNow());
            run.CaptureGeneration(profile.Provider, profile.ToJson(), profile.IsExternal ? estimate.MaximumCostUsd : null);
        }
        catch (ArgumentException exception)
        {
            return Errors.Validation(exception.Message.Split(" (Parameter")[0], nameof(request.Label));
        }

        dataset.Lock(clock.GetUtcNow());
        db.EvaluationRuns.Add(run);
        await db.SaveChangesAsync(cancellationToken);
        signal.Notify();
        await audit.RecordAsync(AuditActions.EvaluationRunRequested, AuditOutcome.Success, "EvaluationRun", run.Id.ToString(),
            new Dictionary<string, string?>
            {
                ["datasetId"] = dataset.Id.ToString(),
                ["cases"] = run.TotalCases.ToString(CultureInfo.InvariantCulture),
                ["provider"] = profile.Provider,
                ["model"] = profile.Model,
                ["thinking"] = profile.ThinkingEnabled ? "true" : "false",
                ["estimatedMaximumCostUsd"] = profile.IsExternal ? estimate.MaximumCostUsd.ToString("0.0000", CultureInfo.InvariantCulture) : null
            },
            cancellationToken: cancellationToken);
        return await GetRunAsync(run.Id, cancellationToken);
    }

    public async Task<Result<EvaluationCostEstimateResponse>> EstimateRunAsync(Guid datasetId, string? generationProvider, bool? thinkingEnabled,
        CancellationToken cancellationToken)
    {
        if (await DenyAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        int cases = await db.EvaluationCases.CountAsync(c => c.DatasetId == datasetId, cancellationToken);
        if (cases == 0 && !await db.EvaluationDatasets.AnyAsync(d => d.Id == datasetId, cancellationToken))
        {
            return Errors.NotFound("dataset");
        }

        Result<(Ai.GenerationProfile Profile, EvaluationCostEstimateResponse Estimate)> resolved =
            await ResolveAsync(cases, generationProvider, thinkingEnabled, cancellationToken);
        return resolved.Succeeded ? resolved.Value.Estimate : resolved.Error!;
    }

    /// <summary>"Active" (default) = the provider active now; "Ollama"/"Local" = the local model; "DeepSeek" = the external provider.</summary>
    private async Task<Result<(Ai.GenerationProfile Profile, EvaluationCostEstimateResponse Estimate)>> ResolveAsync(int questions, string? provider,
        bool? thinking, CancellationToken cancellationToken)
    {
        Ai.RuntimeAiSettings settings = await runtime.GetAsync(cancellationToken);
        string choice = string.IsNullOrWhiteSpace(provider) ? "Active" : provider.Trim();
        Ai.GenerationProfile? profile = choice.ToLowerInvariant() switch
        {
            "active" => settings.ActiveProfile,
            "ollama" or "local" => settings.LocalProfile,
            "deepseek" or "hybrid" => settings.ExternalProfile,
            _ => null
        };
        if (profile is null)
        {
            return Errors.Validation("Choose the active provider, Ollama or DeepSeek.", "GenerationProvider");
        }

        // A run never falls back: its provider is fixed so results stay comparable.
        profile = profile with { FallbackToLocal = false };
        if (thinking is { } t && profile.IsExternal)
        {
            profile = profile with
            {
                ThinkingEnabled = t,
                MaximumOutputTokens = t ? Math.Max(profile.MaximumOutputTokens, Domain.Ai.AiProviderSettingsValues.MinimumThinkingOutputTokens) : profile.MaximumOutputTokens
            };
        }

        (int calls, decimal maximum) = Ai.EvaluationCostEstimator.Estimate(profile, settings.Pricing, aiOptions.Value, questions);
        Ai.BudgetState budget = await ledger.GetBudgetAsync(cancellationToken);
        string explanation = profile.IsExternal
            ? string.Create(CultureInfo.InvariantCulture,
                $"Upper bound for {questions} questions × up to {calls} paid requests each, assuming every input token is a cache miss, every answer uses the full output limit and peak prices. Actual cost is usually much lower. DeepSeek's billing is authoritative.")
            : "Local model: no external requests and no API cost.";
        return (profile, new EvaluationCostEstimateResponse(profile.Provider, profile.Model, profile.Label, profile.ThinkingEnabled, profile.IsExternal, questions,
            calls, maximum, budget.RemainingUsd, !profile.IsExternal || maximum <= budget.RemainingUsd, settings.ApiKeyConfigured, explanation));
    }

    public async Task<Result<EvaluationRunResponse>> CancelRunAsync(Guid id, CancellationToken cancellationToken)
    {
        if (await DenyAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        EvaluationRun? run = await db.EvaluationRuns.SingleOrDefaultAsync(r => r.Id == id, cancellationToken);
        if (run is null)
        {
            return Errors.NotFound("evaluation run");
        }

        if (run.IsFinished)
        {
            return Errors.Conflict("The run has already finished.", ErrorCodes.EvaluationState);
        }

        // A pending run ends at once; a running run stops after the current question.
        if (run.Status == EvaluationRunStatus.Pending)
        {
            run.Finish(EvaluationRunStatus.Cancelled, "Cancelled before it started.", clock.GetUtcNow());
        }
        else
        {
            run.RequestCancellation();
        }

        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(AuditActions.EvaluationRunCancelled, AuditOutcome.Success, "EvaluationRun", id.ToString(), cancellationToken: cancellationToken);
        return await GetRunAsync(id, cancellationToken);
    }

    public async Task<Result<PagedResponse<EvaluationResultResponse>>> ListResultsAsync(Guid runId, string? verdict, string? review, int? page, int? pageSize,
        CancellationToken cancellationToken)
    {
        if (await DenyAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        if (!await db.EvaluationRuns.AnyAsync(r => r.Id == runId, cancellationToken))
        {
            return Errors.NotFound("evaluation run");
        }

        IQueryable<EvaluationResult> query = db.EvaluationResults.AsNoTracking().Where(r => r.RunId == runId);
        if (Enum.TryParse(verdict, ignoreCase: true, out AutomatedVerdict v) && Enum.IsDefined(v))
        {
            query = query.Where(r => r.Verdict == v);
        }

        query = (review ?? string.Empty).ToLowerInvariant() switch
        {
            "reviewed" => query.Where(r => r.HumanVerdict != null),
            "unreviewed" => query.Where(r => r.HumanVerdict == null),
            _ => query
        };
        (int p, int size) = Paging.Normalize(page, pageSize);
        int total = await query.CountAsync(cancellationToken);
        List<EvaluationResult> results = await query.OrderBy(r => r.Ordinal).Skip((p - 1) * size).Take(size).ToListAsync(cancellationToken);
        return new PagedResponse<EvaluationResultResponse>(await MapResultsAsync(results, cancellationToken), p, size, total);
    }

    public async Task<Result<EvaluationResultResponse>> ReviewAsync(Guid resultId, ReviewEvaluationResultRequest request, CancellationToken cancellationToken)
    {
        if (await DenyAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        EvaluationResult? result = await db.EvaluationResults.SingleOrDefaultAsync(r => r.Id == resultId, cancellationToken);
        if (result is null)
        {
            return Errors.NotFound("evaluation result");
        }

        HumanVerdict? verdict = null;
        if (!string.IsNullOrWhiteSpace(request.HumanVerdict))
        {
            if (!Enum.TryParse(request.HumanVerdict, ignoreCase: true, out HumanVerdict parsed) || !Enum.IsDefined(parsed) || int.TryParse(request.HumanVerdict, out _))
            {
                return Errors.Validation("Choose Correct, PartiallyCorrect, Incorrect or Unsupported.", nameof(request.HumanVerdict));
            }

            verdict = parsed;
        }

        try
        {
            result.Review(verdict, request.Notes, subject.UserId, clock.GetUtcNow());
        }
        catch (ArgumentException exception)
        {
            return Errors.Validation(exception.Message.Split(" (Parameter")[0], nameof(request.Notes));
        }

        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(AuditActions.EvaluationResultReviewed, AuditOutcome.Success, "EvaluationResult", resultId.ToString(),
            new Dictionary<string, string?> { ["runId"] = result.RunId.ToString(), ["verdict"] = verdict?.ToString() ?? "cleared" },
            cancellationToken: cancellationToken);
        return (await MapResultsAsync([result], cancellationToken))[0];
    }

    public async Task<Result<EvaluationComparisonResponse>> CompareAsync(Guid baselineId, Guid candidateId, CancellationToken cancellationToken)
    {
        if (await DenyAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        List<EvaluationRun> runs = await db.EvaluationRuns.AsNoTracking().Where(r => r.Id == baselineId || r.Id == candidateId).ToListAsync(cancellationToken);
        EvaluationRun? baseline = runs.SingleOrDefault(r => r.Id == baselineId);
        EvaluationRun? candidate = runs.SingleOrDefault(r => r.Id == candidateId);
        if (baseline is null || candidate is null || baselineId == candidateId)
        {
            return Errors.NotFound("evaluation run");
        }

        List<EvaluationRunResponse> mapped = await MapRunsAsync([baseline, candidate], withMetrics: true, cancellationToken);
        var blocking = new List<string>();
        var differences = new List<string>();
        if (baseline.DatasetId != candidate.DatasetId)
        {
            blocking.Add("The runs used different datasets or dataset versions. Their scores measure different questions and are not compared.");
        }

        if (baseline.Status != EvaluationRunStatus.Completed || candidate.Status != EvaluationRunStatus.Completed)
        {
            blocking.Add("Only completed runs can be compared (a cancelled or failed run did not answer every question).");
        }

        void Diff(string what, string? a, string? b)
        {
            if (!string.Equals(a, b, StringComparison.Ordinal))
            {
                differences.Add($"{what} differs: \"{a ?? "unknown"}\" vs \"{b ?? "unknown"}\".");
            }
        }

        Diff("Generation provider", baseline.GenerationProvider ?? Ai.AiOptions.OllamaProvider, candidate.GenerationProvider ?? Ai.AiOptions.OllamaProvider);
        Diff("Generation model", baseline.GenerationModel, candidate.GenerationModel);
        if (Ai.GenerationProfile.FromJson(baseline.RequestedGeneration)?.ThinkingEnabled != Ai.GenerationProfile.FromJson(candidate.RequestedGeneration)?.ThinkingEnabled)
        {
            differences.Add("Thinking mode differs between the runs.");
        }
        Diff("Embedding space", baseline.EmbeddingSpace, candidate.EmbeddingSpace);
        Diff("Processing pipeline", baseline.PipelineVersion, candidate.PipelineVersion);
        if (!string.Equals(baseline.Configuration, candidate.Configuration, StringComparison.Ordinal))
        {
            differences.Add("Retrieval or assistant settings differ (see each run's configuration).");
        }

        if (baseline.ScopeDocumentCount != candidate.ScopeDocumentCount)
        {
            differences.Add($"The searchable document set changed ({baseline.ScopeDocumentCount} vs {candidate.ScopeDocumentCount} indexed documents).");
        }

        var metrics = new List<MetricDeltaResponse>();
        var caseChanges = new List<CaseChangeResponse>();
        if (blocking.Count == 0)
        {
            foreach (EvaluationMetricResponse b in mapped[0].Metrics!.Metrics)
            {
                EvaluationMetricResponse? c = mapped[1].Metrics!.Metrics.FirstOrDefault(m => m.Name == b.Name);
                metrics.Add(new MetricDeltaResponse(b.Name, b.Source, b.Value, c?.Value, b.Value is { } x && c?.Value is { } y ? y - x : null, b.Unit));
            }

            var before = await db.EvaluationResults.AsNoTracking().Where(r => r.RunId == baselineId).ToDictionaryAsync(r => r.CaseId, cancellationToken);
            var after = await db.EvaluationResults.AsNoTracking().Where(r => r.RunId == candidateId).ToListAsync(cancellationToken);
            Dictionary<Guid, string> questions = await db.EvaluationCases.AsNoTracking().Where(c => c.DatasetId == baseline.DatasetId)
                .ToDictionaryAsync(c => c.Id, c => c.Question, cancellationToken);
            foreach (EvaluationResult result in after.OrderBy(r => r.Ordinal))
            {
                if (before.TryGetValue(result.CaseId, out EvaluationResult? old) && old.Verdict != result.Verdict)
                {
                    caseChanges.Add(new CaseChangeResponse(result.Ordinal, questions.GetValueOrDefault(result.CaseId, string.Empty), old.Verdict.ToString(), result.Verdict.ToString()));
                }
            }
        }

        return new EvaluationComparisonResponse(mapped[0], mapped[1], blocking.Count == 0, blocking, differences, metrics, caseChanges);
    }

    public async Task<Result<string>> ExportResultsCsvAsync(Guid runId, CancellationToken cancellationToken)
    {
        if (await DenyAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        EvaluationRun? run = await db.EvaluationRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == runId, cancellationToken);
        if (run is null)
        {
            return Errors.NotFound("evaluation run");
        }

        List<EvaluationResult> results = await db.EvaluationResults.AsNoTracking().Where(r => r.RunId == runId).OrderBy(r => r.Ordinal).ToListAsync(cancellationToken);
        List<EvaluationResultResponse> mapped = await MapResultsAsync(results, cancellationToken);
        var csv = new StringBuilder();
        csv.AppendLine(Csv.Row("Ordinal", "Category", "Language", "Question", "Expected", "Actual status", "Automated verdict", "Outcome correct",
            "Retrieval hit", "Citation precision", "Required terms found", "Required terms", "Forbidden terms found", "Latency ms",
            "Human verdict", "Human notes", "Cited documents", "Error", "Answer"));
        foreach (EvaluationResultResponse r in mapped)
        {
            csv.AppendLine(Csv.Row(r.Ordinal, r.Category, r.Language, r.Question, r.Expected, r.ActualStatus, r.Verdict, r.OutcomeCorrect, r.RetrievalHit,
                r.CitationPrecision, r.RequiredTermsFound, r.RequiredTermsTotal, r.ForbiddenTermsFound, r.LatencyMs, r.HumanVerdict, r.HumanNotes,
                string.Join("; ", r.CitedDocuments.Select(d => d.Title)), r.Error, r.Answer));
        }

        await audit.RecordAsync(AuditActions.EvaluationExported, AuditOutcome.Success, "EvaluationRun", runId.ToString(),
            new Dictionary<string, string?> { ["rows"] = mapped.Count.ToString(CultureInfo.InvariantCulture) }, cancellationToken: cancellationToken);
        return csv.ToString();
    }

    private async Task<AppError?> DenyAsync(CancellationToken cancellationToken) =>
        (await subjects.ResolveAsync(cancellationToken)).IsAdministrator ? null : Errors.Forbidden();

    private async Task<List<EvaluationDatasetSummaryResponse>> SummariesAsync(List<EvaluationDataset> datasets, CancellationToken cancellationToken)
    {
        Guid[] ids = [.. datasets.Select(d => d.Id)];
        var cases = await db.EvaluationCases.AsNoTracking().Where(c => ids.Contains(c.DatasetId)).GroupBy(c => c.DatasetId)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, cancellationToken);
        var runs = await db.EvaluationRuns.AsNoTracking().Where(r => ids.Contains(r.DatasetId)).GroupBy(r => r.DatasetId)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, cancellationToken);
        Dictionary<Guid, string> names = await NamesAsync(datasets.Select(d => d.CreatedByUserId), cancellationToken);
        return datasets.Select(d => new EvaluationDatasetSummaryResponse(d.Id, d.Name, d.Version, d.Purpose.ToString(), d.Description,
            cases.GetValueOrDefault(d.Id), d.IsLocked, runs.GetValueOrDefault(d.Id), d.CreatedAtUtc, names.GetValueOrDefault(d.CreatedByUserId, "Unknown user"))).ToList();
    }

    private async Task<List<EvaluationRunResponse>> MapRunsAsync(List<EvaluationRun> runs, bool withMetrics, CancellationToken cancellationToken)
    {
        Guid[] datasetIds = [.. runs.Select(r => r.DatasetId).Distinct()];
        var datasets = await db.EvaluationDatasets.AsNoTracking().Where(d => datasetIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, cancellationToken);
        Dictionary<Guid, string> names = await NamesAsync(runs.Select(r => r.RequestedByUserId), cancellationToken);
        Guid[] runIds = [.. runs.Select(r => r.Id)];
        var costs = await db.AiUsageRecords.AsNoTracking().Where(u => u.EvaluationRunId != null && runIds.Contains(u.EvaluationRunId.Value))
            .GroupBy(u => u.EvaluationRunId!.Value)
            .Select(g => new
            {
                g.Key,
                Requests = g.Count(),
                Cost = g.Sum(u => u.Status == Domain.Ai.AiUsageStatus.Reserved ? u.ReservedCostUsd : u.EstimatedCostUsd ?? u.ReservedCostUsd)
            })
            .ToDictionaryAsync(x => x.Key, cancellationToken);
        var output = new List<EvaluationRunResponse>();
        foreach (EvaluationRun run in runs)
        {
            EvaluationMetricsResponse? metrics = null;
            if (withMetrics && run.CompletedCases > 0)
            {
                List<EvaluationResult> results = await db.EvaluationResults.AsNoTracking().Where(r => r.RunId == run.Id).ToListAsync(cancellationToken);
                Dictionary<Guid, EvaluationCase> cases = await db.EvaluationCases.AsNoTracking().Where(c => c.DatasetId == run.DatasetId)
                    .ToDictionaryAsync(c => c.Id, cancellationToken);
                metrics = results.Count == 0 ? null : EvaluationScoring.Metrics(results, cases);
            }

            EvaluationDataset dataset = datasets[run.DatasetId];
            output.Add(new EvaluationRunResponse(run.Id, run.DatasetId, dataset.Name, dataset.Version, dataset.Purpose.ToString(), run.Label,
                run.Status.ToString(), run.CreatedAtUtc, run.StartedAtUtc, run.CompletedAtUtc, run.TotalCases, run.CompletedCases,
                run.CancellationRequested, run.FailureMessage, run.GenerationModel, run.EmbeddingSpace, run.PipelineVersion, run.Configuration,
                run.ScopeDocumentCount, names.GetValueOrDefault(run.RequestedByUserId, "Unknown user"), metrics,
                run.GenerationProvider ?? Ai.AiOptions.OllamaProvider,
                Ai.GenerationLabels.For(run.GenerationProvider ?? Ai.AiOptions.OllamaProvider, run.GenerationModel ?? Ai.GenerationProfile.FromJson(run.RequestedGeneration)?.Model, false),
                Ai.GenerationProfile.FromJson(run.RequestedGeneration)?.ThinkingEnabled, run.EstimatedMaximumCostUsd,
                costs.TryGetValue(run.Id, out var cost) ? cost.Cost : null, costs.TryGetValue(run.Id, out var used) ? used.Requests : 0));
        }

        return output;
    }

    private async Task<List<EvaluationResultResponse>> MapResultsAsync(List<EvaluationResult> results, CancellationToken cancellationToken)
    {
        Guid[] caseIds = [.. results.Select(r => r.CaseId).Distinct()];
        Dictionary<Guid, EvaluationCase> cases = await db.EvaluationCases.AsNoTracking().Where(c => caseIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, cancellationToken);
        Dictionary<Guid, (string Title, bool Active)> titles = await TitlesAsync(
            results.SelectMany(r => r.CitedDocumentIds).Concat(cases.Values.SelectMany(c => c.ExpectedDocumentIds)), cancellationToken);
        Dictionary<Guid, string> reviewers = await NamesAsync(results.Where(r => r.ReviewedByUserId is not null).Select(r => r.ReviewedByUserId!.Value), cancellationToken);
        return results.Select(r =>
        {
            EvaluationCase c = cases[r.CaseId];
            return new EvaluationResultResponse(r.Id, r.Ordinal, c.Question, c.Expected.ToString(), c.Category, c.Language, r.ActualStatus, r.Answer,
                Docs(c.ExpectedDocumentIds, titles), Docs([.. r.CitedDocumentIds.Distinct()], titles), r.OutcomeCorrect, r.RetrievalHit, r.CitationPrecision,
                r.RequiredTermsFound, r.RequiredTermsTotal, r.ForbiddenTermsFound, r.Verdict.ToString(), r.Error, r.LatencyMilliseconds,
                r.HumanVerdict?.ToString(), r.HumanNotes, r.ReviewedByUserId is { } id ? reviewers.GetValueOrDefault(id, "Unknown user") : null, r.ReviewedAtUtc);
        }).ToList();
    }

    private async Task<Dictionary<Guid, (string Title, bool Active)>> TitlesAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken)
    {
        Guid[] distinct = [.. ids.Distinct()];
        return distinct.Length == 0
            ? []
            : (await db.Documents.AsNoTracking().Where(d => distinct.Contains(d.Id)).Select(d => new { d.Id, d.Title, d.Status }).ToListAsync(cancellationToken))
                .ToDictionary(d => d.Id, d => (d.Title, d.Status == DocumentStatus.Active));
    }

    private static List<ExpectedDocumentResponse> Docs(IEnumerable<Guid> ids, Dictionary<Guid, (string Title, bool Active)> titles) =>
        ids.Select(id => titles.TryGetValue(id, out var t) ? new ExpectedDocumentResponse(id, t.Title, t.Active)
            : new ExpectedDocumentResponse(id, "(deleted document)", false)).ToList();

    private async Task<Dictionary<Guid, string>> NamesAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken)
    {
        Guid[] distinct = [.. ids.Distinct()];
        return (await db.Users.AsNoTracking().Where(u => distinct.Contains(u.Id)).Select(u => new { u.Id, u.FirstName, u.LastName }).ToListAsync(cancellationToken))
            .ToDictionary(u => u.Id, u => $"{u.FirstName} {u.LastName}".Trim());
    }
}
