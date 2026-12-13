using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using SecurityPolicy.Application.Evaluation;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Contracts.Evaluation;
using SecurityPolicy.IntegrationTests.Phase2;
using SecurityPolicy.IntegrationTests.Phase4;

namespace SecurityPolicy.IntegrationTests.Phase5;

/// <summary>
/// Administrator AI evaluation with the deterministic test providers: administrator only, dataset contamination
/// checks, locked versions, bounded background runs with recorded configuration, cancellation, human review kept
/// separate from automated verdicts, comparison that refuses incomparable runs, CSV injection protection and
/// analytics without conversation content.
/// </summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class EvaluationTests(PostgresServerFixture postgres) : Phase4TestBase(postgres)
{
    private const string Base = "/api/v1/admin/evaluation";

    private static EvaluationCaseInput Question(string text, string expected = "Answer", string[]? documents = null, string[]? required = null) =>
        new(text, expected, documents, required, null, null, "en", null);

    private static async Task<EvaluationDatasetResponse> CreateAsync(HttpClient admin, string name, string purpose, params EvaluationCaseInput[] cases)
    {
        using HttpResponseMessage response = await admin.PostAsJsonAsync($"{Base}/datasets", new CreateEvaluationDatasetRequest(name, purpose, null, cases));
        Assert.True(response.IsSuccessStatusCode, $"Dataset creation failed with {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return await response.ReadAsync<EvaluationDatasetResponse>();
    }

    private static async Task<EvaluationRunResponse> StartAsync(HttpClient admin, Guid datasetId, string label)
    {
        using HttpResponseMessage response = await admin.PostAsJsonAsync($"{Base}/runs", new StartEvaluationRunRequest(datasetId, label));
        Assert.True(response.IsSuccessStatusCode, $"Run start failed with {(int)response.StatusCode}");
        return await response.ReadAsync<EvaluationRunResponse>();
    }

    private Task<bool> RunNextAsync() => InScopeAsync(sp => sp.GetRequiredService<IEvaluationRunner>().RunNextAsync(CancellationToken.None));

    [DockerFact]
    public async Task EvaluationIsAdministratorOnly()
    {
        using HttpClient admin = await Factory.AdminAsync();
        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        Assert.Equal(HttpStatusCode.Forbidden, (await employee.GetAsync($"{Base}/datasets")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await employee.PostAsJsonAsync($"{Base}/datasets",
            new CreateEvaluationDatasetRequest("X", "Regression", null, [Question("Q?")]))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await employee.GetAsync($"{Base}/analytics")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await employee.GetAsync($"{Base}/analytics.csv")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Factory.Client().GetAsync($"{Base}/runs")).StatusCode);
    }

    [DockerFact]
    public async Task DatasetsArePurposeSeparatedVersionedAndValidated()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        DocumentDetailsResponse policy = await IndexedPolicyAsync(admin, category, "Fictional Password Standard", "Internal",
            "Passwords must be at least 12 characters long.");

        EvaluationDatasetResponse tuning = await CreateAsync(admin, "Passwords", "Tuning",
            Question("How long must passwords be?", documents: ["Fictional Password Standard"], required: ["12"]));
        Assert.Equal(policy.Id, Assert.Single(Assert.Single(tuning.Cases).ExpectedDocuments).Id);

        // The same question (ignoring case and punctuation) in an acceptance set is contamination.
        using (HttpResponseMessage contaminated = await admin.PostAsJsonAsync($"{Base}/datasets", new CreateEvaluationDatasetRequest(
                   "Acceptance A", "Acceptance", null, [Question("how long must PASSWORDS be")])))
        {
            Assert.Equal(HttpStatusCode.Conflict, contaminated.StatusCode);
            Assert.Equal(ErrorCodes.DatasetContamination, await contaminated.ProblemCodeAsync());
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"{Base}/datasets", new CreateEvaluationDatasetRequest(
            "Unknown doc", "Regression", null, [Question("Q?", documents: ["No such publication"])]))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"{Base}/datasets", new CreateEvaluationDatasetRequest(
            "Bad purpose", "Training", null, [Question("Q?")]))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"{Base}/datasets", new CreateEvaluationDatasetRequest(
            "Passwords", "Tuning", null, [Question("Another question?")]))).StatusCode); // same name → must be a new version

        using HttpResponseMessage v2 = await admin.PostAsJsonAsync($"{Base}/datasets", new CreateEvaluationDatasetRequest(
            "ignored", "Tuning", null, [Question("How long must passwords be?"), Question("Who approves exceptions?")], tuning.Summary.Id));
        Assert.True(v2.IsSuccessStatusCode);
        EvaluationDatasetSummaryResponse second = (await v2.ReadAsync<EvaluationDatasetResponse>()).Summary;
        Assert.Equal(("Passwords", 2, "Tuning"), (second.Name, second.Version, second.Purpose));
    }

    [DockerFact]
    public async Task RunsRecordConfigurationScoreAutomaticallyAndKeepHumanReviewSeparate()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        await IndexedPolicyAsync(admin, category, "Fictional Password Standard", "Internal", "Passwords must be at least 12 characters long.");
        EvaluationDatasetResponse dataset = await CreateAsync(admin, "Regression set", "Regression",
            Question("How long must passwords be?", documents: ["Fictional Password Standard"]),
            Question("=HYPERLINK(\"http://example.test\",\"click\")", "InsufficientEvidence"));

        EvaluationRunResponse queued = await StartAsync(admin, dataset.Summary.Id, "baseline");
        Assert.Equal("Pending", queued.Status);
        Assert.True((await (await admin.GetAsync($"{Base}/datasets/{dataset.Summary.Id}")).ReadAsync<EvaluationDatasetResponse>()).Summary.Locked);
        Assert.True(await RunNextAsync());
        Assert.False(await RunNextAsync());

        EvaluationRunResponse run = await (await admin.GetAsync($"{Base}/runs/{queued.Id}")).ReadAsync<EvaluationRunResponse>();
        Assert.Equal("Completed", run.Status);
        Assert.Equal(2, run.CompletedCases);
        Assert.False(string.IsNullOrEmpty(run.GenerationModel));
        Assert.Equal(TestSpace, run.EmbeddingSpace);
        Assert.False(string.IsNullOrEmpty(run.PipelineVersion));
        Assert.False(string.IsNullOrEmpty(run.Configuration));
        Assert.Equal(1, run.ScopeDocumentCount);
        EvaluationMetricsResponse metrics = run.Metrics!;
        Assert.Equal(2, metrics.Results);
        Assert.Equal(0, metrics.Reviewed);
        Assert.All(metrics.Metrics, m => Assert.Contains(m.Source, new[] { "Automated", "Human" }));
        Assert.All(metrics.Metrics.Where(m => m.Source == "Human"), m => Assert.Null(m.Value)); // nothing reviewed → no value, not 0
        Assert.All(metrics.Metrics.Where(m => m.Denominator == 0), m => Assert.Null(m.Value));

        PagedResponse<EvaluationResultResponse> results = await (await admin.GetAsync($"{Base}/runs/{run.Id}/results")).ReadAsync<PagedResponse<EvaluationResultResponse>>();
        Assert.Equal(2, results.TotalCount);
        EvaluationResultResponse first = results.Items.Single(r => r.Ordinal == 1);
        string automated = first.Verdict;
        using (HttpResponseMessage reviewed = await admin.PutAsJsonAsync($"{Base}/results/{first.Id}/review", new ReviewEvaluationResultRequest("Incorrect", "Fictional note")))
        {
            EvaluationResultResponse after = await reviewed.ReadAsync<EvaluationResultResponse>();
            Assert.Equal("Incorrect", after.HumanVerdict);
            Assert.Equal(automated, after.Verdict); // review never overwrites the automated verdict
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"{Base}/results/{first.Id}/review",
            new ReviewEvaluationResultRequest("Great", null))).StatusCode);
        Assert.Equal(1, (await (await admin.GetAsync($"{Base}/runs/{run.Id}")).ReadAsync<EvaluationRunResponse>()).Metrics!.Reviewed);

        // CSV export: every field quoted, formula-like values neutralized.
        using HttpResponseMessage csv = await admin.GetAsync($"{Base}/runs/{run.Id}/results.csv");
        Assert.Equal(HttpStatusCode.OK, csv.StatusCode);
        Assert.Equal("text/csv", csv.Content.Headers.ContentType!.MediaType);
        string text = await csv.Content.ReadAsStringAsync();
        Assert.Contains("\"'=HYPERLINK(", text, StringComparison.Ordinal);
        Assert.DoesNotContain(",\"=HYPERLINK(", text, StringComparison.Ordinal);
        Assert.DoesNotContain(",=", text, StringComparison.Ordinal);
    }

    [DockerFact]
    public async Task RunsCanBeCancelledAndIncomparableRunsAreFlagged()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        await IndexedPolicyAsync(admin, category, "Fictional Visitor Policy", "Internal", "Visitors must wear a badge at all times.");
        EvaluationDatasetResponse a = await CreateAsync(admin, "Set A", "Regression", Question("Must visitors wear a badge?"));
        EvaluationDatasetResponse b = await CreateAsync(admin, "Set B", "Regression", Question("Who escorts visitors?"));

        EvaluationRunResponse cancelled = await StartAsync(admin, a.Summary.Id, "to cancel");
        EvaluationRunResponse afterCancel = await (await admin.PostAsync($"{Base}/runs/{cancelled.Id}/cancel", null)).ReadAsync<EvaluationRunResponse>();
        Assert.Equal("Cancelled", afterCancel.Status); // a pending run ends immediately
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"{Base}/runs/{cancelled.Id}/cancel", null)).StatusCode);
        Assert.False(await RunNextAsync());

        EvaluationRunResponse runA1 = await StartAsync(admin, a.Summary.Id, "a1");
        EvaluationRunResponse runA2 = await StartAsync(admin, a.Summary.Id, "a2");
        EvaluationRunResponse runB = await StartAsync(admin, b.Summary.Id, "b");
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"{Base}/runs", new StartEvaluationRunRequest(a.Summary.Id, "fourth"))).StatusCode);

        EvaluationComparisonResponse pending = await (await admin.GetAsync($"{Base}/compare?baseline={runA1.Id}&candidate={runA2.Id}")).ReadAsync<EvaluationComparisonResponse>();
        Assert.False(pending.Comparable);
        Assert.NotEmpty(pending.Blocking);

        while (await RunNextAsync())
        {
        }

        EvaluationComparisonResponse same = await (await admin.GetAsync($"{Base}/compare?baseline={runA1.Id}&candidate={runA2.Id}")).ReadAsync<EvaluationComparisonResponse>();
        Assert.True(same.Comparable);
        Assert.Empty(same.Blocking);
        Assert.NotEmpty(same.Metrics);

        EvaluationComparisonResponse different = await (await admin.GetAsync($"{Base}/compare?baseline={runA1.Id}&candidate={runB.Id}")).ReadAsync<EvaluationComparisonResponse>();
        Assert.False(different.Comparable);
        Assert.Empty(different.Metrics); // no deltas between different datasets
        Assert.Contains(different.Blocking, s => s.Contains("dataset", StringComparison.OrdinalIgnoreCase));
    }

    [DockerFact]
    public async Task AnalyticsContainAggregatesButNoConversationContent()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        await IndexedPolicyAsync(admin, category, "Fictional Clean Desk Policy", "Internal", "Desks must be cleared of papers at the end of each day.");
        const string question = "What must happen to papers on desks at the end of the day codename MAGENTA?";
        await AskNewAsync(employee, question);

        using HttpResponseMessage response = await admin.GetAsync($"{Base}/analytics");
        string body = await response.Content.ReadAsStringAsync();
        AssistantAnalyticsResponse analytics = await response.ReadAsync<AssistantAnalyticsResponse>();
        Assert.True(analytics.Questions >= 1);
        Assert.Equal(1, analytics.ActiveUsers);
        Assert.DoesNotContain("MAGENTA", body, StringComparison.Ordinal);
        Assert.DoesNotContain("employee@example.test", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Desks must be cleared", body, StringComparison.Ordinal);

        string csv = await (await admin.GetAsync($"{Base}/analytics.csv")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("MAGENTA", csv, StringComparison.Ordinal);
        Assert.DoesNotContain("employee@example.test", csv, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync($"{Base}/analytics?from=2026-01-01T00:00:00Z&to=2025-01-01T00:00:00Z")).StatusCode);
    }
}
