using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SecurityPolicy.Application.Ai;
using SecurityPolicy.Application.Evaluation;
using SecurityPolicy.Contracts.Ai;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Contracts.Evaluation;
using SecurityPolicy.Domain.Ai;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Infrastructure.Ai;
using SecurityPolicy.IntegrationTests.Phase2;
using SecurityPolicy.IntegrationTests.Phase4;

namespace SecurityPolicy.IntegrationTests.HybridAi;

/// <summary>
/// Hybrid AI (Local / Hybrid modes) against the real API and a disposable pgvector database. DeepSeek is replaced by a
/// recording HTTP handler that answers through the deterministic test generator, so no request can reach the real service
/// and every payload that would have been sent can be inspected.
/// </summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class HybridAiTests(PostgresServerFixture postgres) : Phase4TestBase(postgres)
{
    private const string ApiKey = "sk-integration-test-not-real";
    private const string Settings = "/api/v1/ai/provider/settings";
    private const string Rule = "Passwords must be at least 12 characters long.";
    private const string Secret = "SILVER-FALCON";

    private readonly FakeDeepSeek deepSeek = new();

    protected override void Configure(IWebHostBuilder builder)
    {
        base.Configure(builder);
        builder.UseSetting("Ai:DeepSeek:ApiKey", ApiKey);
        builder.UseSetting("Ai:DeepSeek:RetryBaseDelayMilliseconds", "50");
        deepSeek.Generator = () => Factory.Services.GetRequiredService<TestChatProvider>();
        builder.ConfigureTestServices(services => services.AddHttpClient<DeepSeekClient>().ConfigurePrimaryHttpMessageHandler(() => deepSeek));
    }

    [DockerFact]
    public async Task ProviderSettingsAreAdministratorOnlyAndNeverExposeTheKey()
    {
        using HttpClient admin = await Factory.AdminAsync();
        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        Assert.Equal(HttpStatusCode.Forbidden, (await employee.GetAsync(Settings)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await employee.PutAsJsonAsync(Settings, Update(await GetAsync(admin), AiOperatingMode.Hybrid))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await employee.PostAsJsonAsync("/api/v1/ai/provider/test", new AiConnectionTestRequest("DeepSeek"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await employee.GetAsync("/api/v1/ai/provider/usage")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Factory.Client().GetAsync(Settings)).StatusCode);

        string raw = await (await admin.GetAsync(Settings)).Content.ReadAsStringAsync();
        Assert.DoesNotContain(ApiKey, raw, StringComparison.Ordinal);
        AiProviderSettingsResponse settings = await GetAsync(admin);
        Assert.Equal(("Local", false, true, 5m), (settings.Mode, settings.ActiveIsExternal, settings.ApiKeyConfigured, settings.SpendingLimitUsd));
        Assert.Equal(TestSpace, settings.EmbeddingSpace);
        Assert.False(settings.ThinkingEnabled);
        Assert.False(settings.FallbackToLocal);
        Assert.Empty(deepSeek.Requests);
    }

    [DockerFact]
    public async Task LocalModeMakesNoExternalRequests()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        await IndexedPolicyAsync(admin, category, "Fictional Password Policy", "Internal", Rule);
        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");

        AskQuestionResponse response = await AskNewAsync(employee, "How many characters long must passwords be at least?");
        Assert.Equal("Answered", response.Answer.Status);
        Assert.StartsWith("Test provider", response.Answer.GeneratedBy, StringComparison.Ordinal);
        Assert.Empty(deepSeek.Requests);
        Assert.Equal(0, await Factory.WithDbAsync(db => db.AiUsageRecords.CountAsync()));
        AiAvailabilityResponse availability = await (await employee.GetAsync("/api/v1/assistant/availability")).ReadAsync<AiAvailabilityResponse>();
        Assert.False(availability.ExternalProcessing);
    }

    [DockerFact]
    public async Task HybridModeSendsOnlyAuthorizedPassagesTracksUsageAndLabelsAnswers()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        await IndexedPolicyAsync(admin, category, "Fictional Password Policy", "Internal", Rule);
        DocumentDetailsResponse secret = await UploadAsync(admin, category,
            Policy("Executive Travel Rules", $"Executives travelling abroad must carry the loaner laptop codename {Secret}."),
            "travel.docx", Docx, "Restricted", "Executive Travel Rules");
        await WaitForIndexedAsync(secret.CurrentVersion!.Id);
        var (employeeId, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");

        AiProviderSettingsResponse local = await GetAsync(admin);
        AiProviderSettingsResponse hybrid = await PutAsync(admin, Update(local, AiOperatingMode.Hybrid));
        Assert.Equal(("Hybrid", true, "Hybrid AI — DeepSeek Flash"), (hybrid.Mode, hybrid.ActiveIsExternal, hybrid.ActiveLabel));
        Assert.Equal(local.EmbeddingSpace, hybrid.EmbeddingSpace); // embeddings unchanged
        Assert.All(deepSeek.Requests, r => Assert.Equal("GET", r.Method)); // activation used only the free checks
        deepSeek.Clear();

        AiAvailabilityResponse availability = await (await employee.GetAsync("/api/v1/assistant/availability")).ReadAsync<AiAvailabilityResponse>();
        Assert.True(availability.ExternalProcessing);
        Assert.Equal("Hybrid", availability.Mode);

        AskQuestionResponse answered = await AskNewAsync(employee, "How many characters long must passwords be at least?");
        Assert.Equal("Answered", answered.Answer.Status);
        Assert.Equal("Hybrid AI — DeepSeek Flash", answered.Answer.GeneratedBy);
        Assert.False(answered.Answer.FromTestProvider);
        Assert.Contains(deepSeek.ChatBodies, b => b.Contains("12 characters", StringComparison.Ordinal));

        // The restricted document is never retrieved for this employee, so its text can never be in a DeepSeek payload.
        AskQuestionResponse denied = await AskNewAsync(employee, "Which loaner laptop must executives travelling abroad carry?");
        Assert.NotEqual("Answered", denied.Answer.Status);
        Assert.All(deepSeek.ChatBodies, b => Assert.DoesNotContain(Secret, b, StringComparison.Ordinal));
        Assert.All(deepSeek.ChatBodies, b => Assert.DoesNotContain("Executive Travel", b, StringComparison.Ordinal));

        // Nothing secret about the application is sent either.
        Assert.All(deepSeek.ChatBodies, b =>
        {
            Assert.DoesNotContain(ApiKey, b, StringComparison.Ordinal);
            Assert.DoesNotContain("employee@example.test", b, StringComparison.Ordinal);
            Assert.DoesNotContain(employeeId.ToString(), b, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Password=", b, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("\"thinking\":{\"type\":\"disabled\"}", b, StringComparison.Ordinal);
        });
        Assert.All(deepSeek.Requests, r => Assert.Equal("Bearer " + ApiKey, r.Authorization));

        // Usage: one record per external call, metadata only.
        List<AiUsageRecord> usage = await Factory.WithDbAsync(db => db.AiUsageRecords.AsNoTracking().ToListAsync());
        Assert.Equal(deepSeek.ChatBodies.Count, usage.Count);
        Assert.All(usage, u => Assert.Equal((AiUsageStatus.Succeeded, "DeepSeek", true), (u.Status, u.Provider, u.UsageReported)));
        Assert.Contains(usage, u => u.Operation == AiOperation.QueryUnderstanding);
        Assert.Contains(usage, u => u.Operation == AiOperation.AnswerGeneration);
        Assert.All(usage, u => Assert.True(u.EstimatedCostUsd > 0 && u.EstimatedCostUsd <= u.ReservedCostUsd));

        AiUsageDashboardResponse dashboard = await (await admin.GetAsync("/api/v1/ai/provider/usage")).ReadAsync<AiUsageDashboardResponse>();
        Assert.Equal(usage.Count, dashboard.Requests);
        Assert.Equal(0.6, dashboard.CacheHitRate);
        Assert.Equal(usage.Sum(u => u.EstimatedCostUsd!.Value), dashboard.EstimatedCostUsd);
        Assert.NotEmpty(dashboard.ByOperation);

        ConversationMessage stored = await Factory.WithDbAsync(db => db.ConversationMessages.AsNoTracking().SingleAsync(m => m.Id == answered.Answer.Id));
        Assert.Equal(("DeepSeek", false), (stored.GenerationProvider, stored.GenerationFallback));

        // Back to Local: no further external requests, and the earlier answer keeps its Hybrid label.
        AiProviderSettingsResponse back = await PutAsync(admin, Update(await GetAsync(admin), AiOperatingMode.Local));
        Assert.Equal("Local", back.Mode);
        deepSeek.Clear();
        AskQuestionResponse localAnswer = await AskAsync(employee, answered.ConversationId, "And how long must passwords be?");
        Assert.StartsWith("Test provider", localAnswer.Answer.GeneratedBy, StringComparison.Ordinal);
        Assert.Empty(deepSeek.Requests);
        ConversationResponse conversation = await (await employee.GetAsync($"/api/v1/assistant/conversations/{answered.ConversationId}"))
            .ReadAsync<ConversationResponse>();
        Assert.Equal("Hybrid AI — DeepSeek Flash", conversation.Messages.Single(m => m.Id == answered.Answer.Id).GeneratedBy);

        // Audit: mode changes with old and new values, never the key.
        List<AuditLog> audits = await Factory.WithDbAsync(db => db.AuditLogs.AsNoTracking().Where(a => a.Action == AuditActions.AiModeChanged).ToListAsync());
        Assert.Equal(2, audits.Count);
        Assert.Contains(audits, a => a.Metadata!["oldMode"] == "Local" && a.Metadata["newMode"] == "Hybrid");
        Assert.Contains(audits, a => a.Metadata!["oldMode"] == "Hybrid" && a.Metadata["newMode"] == "Local");
        Assert.All(await Factory.WithDbAsync(db => db.AuditLogs.AsNoTracking().ToListAsync()),
            a => Assert.DoesNotContain(a.Metadata?.Values.ToList() ?? [], v => v != null && v.Contains(ApiKey, StringComparison.Ordinal)));
    }

    [DockerFact]
    public async Task ActivationIsRejectedWhenTheConnectionCheckFailsAndThePreviousModeIsKept()
    {
        using HttpClient admin = await Factory.AdminAsync();
        deepSeek.Status = HttpStatusCode.Unauthorized;
        using HttpResponseMessage response = await admin.PutAsJsonAsync(Settings, Update(await GetAsync(admin), AiOperatingMode.Hybrid));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        string problem = await response.Content.ReadAsStringAsync();
        Assert.Contains("not activated", problem, StringComparison.Ordinal);
        Assert.DoesNotContain(ApiKey, problem, StringComparison.Ordinal);
        AiProviderSettingsResponse after = await GetAsync(admin);
        Assert.Equal(("Local", false), (after.Mode, after.ActiveIsExternal));
        Assert.Equal(1, await Factory.WithDbAsync(db => db.AuditLogs.CountAsync(a => a.Action == AuditActions.AiProviderSettingsRejected)));
        Assert.DoesNotContain(deepSeek.Requests, r => r.Method == "POST"); // nothing billable
    }

    [DockerFact]
    public async Task InvalidAndStaleChangesAreRejected()
    {
        using HttpClient admin = await Factory.AdminAsync();
        AiProviderSettingsResponse current = await GetAsync(admin);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(Settings, Update(current, AiOperatingMode.Local) with { TimeoutSeconds = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(Settings,
            Update(current, AiOperatingMode.Local) with { ThinkingEnabled = true, MaximumOutputTokens = 512 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(Settings, Update(current, AiOperatingMode.Local) with { Mode = "Cloud" })).StatusCode);

        AiProviderSettingsResponse saved = await PutAsync(admin, Update(current, AiOperatingMode.Local) with { SpendingLimitUsd = 2m });
        Assert.Equal(2m, saved.SpendingLimitUsd);
        using HttpResponseMessage stale = await admin.PutAsJsonAsync(Settings, Update(current, AiOperatingMode.Local) with { SpendingLimitUsd = 3m });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(ErrorCodes.ConcurrencyConflict, await stale.ProblemCodeAsync());
        Assert.Equal(2m, (await GetAsync(admin)).SpendingLimitUsd);
        Assert.Contains(await Factory.WithDbAsync(db => db.AuditLogs.AsNoTracking().Where(a => a.Action == AuditActions.AiProviderSettingsChanged).ToListAsync()),
            a => a.Metadata!.Values.Any(v => v != null && v.Contains("5", StringComparison.Ordinal) && v.Contains("-> 2", StringComparison.Ordinal)));
    }

    [DockerFact]
    public async Task AnExhaustedBudgetBlocksExternalRequestsBeforeTheyAreSent()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        await IndexedPolicyAsync(admin, category, "Fictional Password Policy", "Internal", Rule);
        await PutAsync(admin, Update(await GetAsync(admin), AiOperatingMode.Hybrid) with { SpendingLimitUsd = 0m });
        deepSeek.Clear();

        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        AskQuestionResponse response = await AskNewAsync(employee, "How many characters long must passwords be at least?");
        Assert.Equal("Unavailable", response.Answer.Status);
        Assert.Contains("usage limit", response.Answer.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(deepSeek.ChatBodies);
        Assert.Equal(0, await Factory.WithDbAsync(db => db.AiUsageRecords.CountAsync()));
    }

    [DockerFact]
    public async Task ConcurrentReservationsNeverExceedTheLimit()
    {
        using HttpClient admin = await Factory.AdminAsync();
        await PutAsync(admin, Update(await GetAsync(admin), AiOperatingMode.Local) with { SpendingLimitUsd = 0.05m });

        async Task<bool> ReserveAsync()
        {
            using IServiceScope scope = Factory.Services.CreateScope();
            try
            {
                await scope.ServiceProvider.GetRequiredService<IAiUsageLedger>().ReserveAsync(
                    new UsageReservation("DeepSeek", "deepseek-flash", AiOperation.AnswerGeneration, false, 1, 0.01m, null), CancellationToken.None);
                return true;
            }
            catch (AiProviderException exception) when (exception.Kind == AiFailureKind.BudgetExhausted)
            {
                return false;
            }
        }

        bool[] outcomes = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(ReserveAsync)));
        Assert.Equal(5, outcomes.Count(o => o));
        BudgetState budget = await InScopeAsync(sp => sp.GetRequiredService<IAiUsageLedger>().GetBudgetAsync(CancellationToken.None));
        Assert.Equal((0.05m, 0m, 0.05m, 0m), (budget.LimitUsd, budget.CommittedUsd, budget.InFlightUsd, budget.RemainingUsd));
    }

    [DockerFact]
    public async Task FallbackToLocalIsOptionalAndLabelled()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        await IndexedPolicyAsync(admin, category, "Fictional Password Policy", "Internal", Rule);
        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");

        await PutAsync(admin, Update(await GetAsync(admin), AiOperatingMode.Hybrid));
        deepSeek.ChatStatus = HttpStatusCode.ServiceUnavailable;
        AskQuestionResponse withoutFallback = await AskNewAsync(employee, "How many characters long must passwords be at least?");
        Assert.Equal("Unavailable", withoutFallback.Answer.Status);
        Assert.Equal(0, Chat.Calls);

        await PutAsync(admin, Update(await GetAsync(admin), AiOperatingMode.Hybrid) with { FallbackToLocal = true });
        AskQuestionResponse withFallback = await AskNewAsync(employee, "How many characters long must passwords be at least?");
        Assert.Equal("Answered", withFallback.Answer.Status);
        Assert.EndsWith("(local fallback)", withFallback.Answer.GeneratedBy, StringComparison.Ordinal);
        ConversationMessage stored = await Factory.WithDbAsync(db => db.ConversationMessages.AsNoTracking().SingleAsync(m => m.Id == withFallback.Answer.Id));
        Assert.Equal((AiOptions.TestProvider, true), (stored.GenerationProvider, stored.GenerationFallback));
        Assert.All(await Factory.WithDbAsync(db => db.AiUsageRecords.AsNoTracking().ToListAsync()), u => Assert.Equal(AiUsageStatus.Failed, u.Status));
    }

    [DockerFact]
    public async Task ConnectionTestsReportStatusAndTheOptionalPromptIsTracked()
    {
        using HttpClient admin = await Factory.AdminAsync();
        AiConnectionTestResponse free = await (await admin.PostAsJsonAsync("/api/v1/ai/provider/test", new AiConnectionTestRequest("DeepSeek")))
            .ReadAsync<AiConnectionTestResponse>();
        Assert.True(free.Succeeded);
        Assert.Equal((true, true, true, true, true), (free.ApiKeyConfigured!.Value, free.Reachable, free.Authenticated!.Value, free.ModelAvailable, free.BalanceSufficient!.Value));
        Assert.Equal(4.20m, Assert.Single(free.Balances).TotalBalance);
        Assert.False(free.TestPromptSent);
        Assert.Empty(deepSeek.ChatBodies);

        AiConnectionTestResponse prompt = await (await admin.PostAsJsonAsync("/api/v1/ai/provider/test", new AiConnectionTestRequest("DeepSeek", true)))
            .ReadAsync<AiConnectionTestResponse>();
        Assert.True(prompt.TestPromptSent);
        Assert.Single(deepSeek.ChatBodies);
        AiUsageRecord record = await Factory.WithDbAsync(db => db.AiUsageRecords.AsNoTracking().SingleAsync());
        Assert.Equal(AiOperation.ConnectionTest, record.Operation);

        deepSeek.Status = HttpStatusCode.PaymentRequired;
        AiConnectionTestResponse poor = await (await admin.PostAsJsonAsync("/api/v1/ai/provider/test", new AiConnectionTestRequest("DeepSeek")))
            .ReadAsync<AiConnectionTestResponse>();
        Assert.False(poor.Succeeded);
        Assert.Equal("InsufficientBalance", poor.FailureKind);
        Assert.Equal(3, await Factory.WithDbAsync(db => db.AuditLogs.CountAsync(a => a.Action == AuditActions.AiProviderConnectionTested)));
    }

    [DockerFact]
    public async Task PaidEvaluationRunsNeedConfirmationUseOneProfileAndLeaveTheGlobalSettingAlone()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        await IndexedPolicyAsync(admin, category, "Fictional Password Standard", "Internal", Rule);
        using HttpResponseMessage created = await admin.PostAsJsonAsync("/api/v1/admin/evaluation/datasets", new CreateEvaluationDatasetRequest("Hybrid set", "Regression", null,
            [new EvaluationCaseInput("How long must passwords be?", "Answer", ["Fictional Password Standard"], null, null, null, "en", null)]));
        Guid datasetId = (await created.ReadAsync<EvaluationDatasetResponse>()).Summary.Id;

        EvaluationCostEstimateResponse local = await (await admin.GetAsync($"/api/v1/admin/evaluation/datasets/{datasetId}/estimate?provider=Ollama"))
            .ReadAsync<EvaluationCostEstimateResponse>();
        Assert.Equal((false, 0m), (local.IsExternal, local.MaximumCostUsd));
        EvaluationCostEstimateResponse paid = await (await admin.GetAsync($"/api/v1/admin/evaluation/datasets/{datasetId}/estimate?provider=DeepSeek"))
            .ReadAsync<EvaluationCostEstimateResponse>();
        Assert.True(paid.IsExternal);
        Assert.True(paid.MaximumCostUsd > 0 && paid.WithinBudget);

        using (HttpResponseMessage unconfirmed = await admin.PostAsJsonAsync("/api/v1/admin/evaluation/runs", new StartEvaluationRunRequest(datasetId, "paid", "DeepSeek")))
        {
            Assert.False(unconfirmed.IsSuccessStatusCode);
            Assert.Equal(ErrorCodes.CostConfirmationRequired, await unconfirmed.ProblemCodeAsync());
        }

        EvaluationRunResponse run = await (await admin.PostAsJsonAsync("/api/v1/admin/evaluation/runs",
            new StartEvaluationRunRequest(datasetId, "paid", "DeepSeek", ConfirmEstimatedCost: true))).ReadAsync<EvaluationRunResponse>();
        Assert.Equal("DeepSeek", run.GenerationProvider);
        Assert.Equal("Local", (await GetAsync(admin)).Mode); // the global setting is unchanged

        Assert.True(await InScopeAsync(sp => sp.GetRequiredService<IEvaluationRunner>().RunNextAsync(CancellationToken.None)));
        EvaluationRunResponse finished = await (await admin.GetAsync($"/api/v1/admin/evaluation/runs/{run.Id}")).ReadAsync<EvaluationRunResponse>();
        Assert.Equal("Completed", finished.Status);
        Assert.Equal("deepseek-flash", finished.GenerationModel);
        Assert.True(finished.ExternalRequests > 0);
        Assert.True(finished.ExternalCostUsd <= finished.EstimatedMaximumCostUsd);
        Assert.All(await Factory.WithDbAsync(db => db.AiUsageRecords.AsNoTracking().ToListAsync()), u => Assert.Equal(run.Id, u.EvaluationRunId));
        Assert.Equal(finished.ExternalRequests, deepSeek.ChatBodies.Count); // every generation call of the run went through DeepSeek
    }

    private static async Task<AiProviderSettingsResponse> GetAsync(HttpClient admin) =>
        await (await admin.GetAsync(Settings)).ReadAsync<AiProviderSettingsResponse>();

    private static async Task<AiProviderSettingsResponse> PutAsync(HttpClient admin, UpdateAiProviderSettingsRequest request)
    {
        using HttpResponseMessage response = await admin.PutAsJsonAsync(Settings, request);
        Assert.True(response.IsSuccessStatusCode, $"Settings update failed with {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return await response.ReadAsync<AiProviderSettingsResponse>();
    }

    private static UpdateAiProviderSettingsRequest Update(AiProviderSettingsResponse s, AiOperatingMode mode) =>
        new(mode.ToString(), s.DeepSeekModel, s.ThinkingEnabled, s.MaximumOutputTokens, s.TimeoutSeconds, s.FallbackToLocal, s.SpendingLimitUsd, s.Pricing, s.Version);

    /// <summary>
    /// Stands in for api.deepseek.com: free endpoints return a healthy account; chat completions are decoded and answered by the
    /// deterministic test generator (so the real pipeline runs end to end) and wrapped in a DeepSeek-shaped response with usage.
    /// </summary>
    private sealed class FakeDeepSeek : HttpMessageHandler
    {
        public sealed record Sent(string Method, string Path, string? Authorization, string Body);

        private readonly ConcurrentQueue<Sent> requests = new();

        public Func<TestChatProvider>? Generator { get; set; }

        /// <summary>Status for every endpoint (null = healthy).</summary>
        public HttpStatusCode? Status { get; set; }

        /// <summary>Status for chat completions only (null = healthy).</summary>
        public HttpStatusCode? ChatStatus { get; set; }

        public IReadOnlyList<Sent> Requests => [.. requests];

        public IReadOnlyList<string> ChatBodies => [.. requests.Where(r => r.Path.EndsWith("chat/completions", StringComparison.Ordinal)).Select(r => r.Body)];

        public void Clear() => requests.Clear();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            string path = request.RequestUri!.AbsolutePath;
            requests.Enqueue(new Sent(request.Method.Method, path, request.Headers.Authorization?.ToString(), body));
            Assert.Equal("api.deepseek.com", request.RequestUri.Host); // the configured endpoint, over HTTPS
            Assert.Equal(Uri.UriSchemeHttps, request.RequestUri.Scheme);

            if (Status is { } status)
            {
                return Json(status, "{\"error\":{\"message\":\"simulated\"}}");
            }

            if (path.EndsWith("/models", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, "{\"object\":\"list\",\"data\":[{\"id\":\"deepseek-flash\",\"object\":\"model\"}]}");
            }

            if (path.EndsWith("/user/balance", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, "{\"is_available\":true,\"balance_infos\":[{\"currency\":\"USD\",\"total_balance\":\"4.20\",\"granted_balance\":\"0.00\",\"topped_up_balance\":\"4.20\"}]}");
            }

            if (ChatStatus is { } chatStatus)
            {
                return Json(chatStatus, "{\"error\":{\"message\":\"simulated\"}}");
            }

            using JsonDocument json = JsonDocument.Parse(body);
            JsonElement[] messages = [.. json.RootElement.GetProperty("messages").EnumerateArray()];
            string system = messages[0].GetProperty("content").GetString()!;
            string? schema = null;
            int marker = system.IndexOf(DeepSeekChatProvider.SchemaInstruction, StringComparison.Ordinal);
            if (marker >= 0)
            {
                schema = system[(marker + DeepSeekChatProvider.SchemaInstruction.Length)..];
                system = system[..marker];
            }

            ChatTurn[] turns = [.. messages.Skip(1).Select(m => new ChatTurn(m.GetProperty("role").GetString() == "user" ? ChatRole.User : ChatRole.Assistant,
                m.GetProperty("content").GetString()!))];
            ChatCompletionResult result = await Generator!().CompleteAsync(
                new ChatCompletionRequest(system, turns, schema, json.RootElement.GetProperty("max_tokens").GetInt32()), cancellationToken);
            string response = JsonSerializer.Serialize(new
            {
                id = "test",
                model = "deepseek-flash",
                choices = new[] { new { index = 0, message = new { role = "assistant", content = result.Content, reasoning_content = "never shown" }, finish_reason = "stop" } },
                usage = new { prompt_tokens = 1000, completion_tokens = 100, prompt_cache_hit_tokens = 600, prompt_cache_miss_tokens = 400 }
            });
            return Json(HttpStatusCode.OK, response);
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
