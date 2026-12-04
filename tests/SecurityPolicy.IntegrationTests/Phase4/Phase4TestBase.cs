using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SecurityPolicy.Application.Ai;
using SecurityPolicy.Contracts.Ai;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Domain.Ai;
using SecurityPolicy.Infrastructure.Ai;
using SecurityPolicy.IntegrationTests.Phase2;
using SecurityPolicy.IntegrationTests.Phase3;
using SecurityPolicy.Tests.Shared;
using static SecurityPolicy.Tests.Shared.TestDocuments;

namespace SecurityPolicy.IntegrationTests.Phase4;

/// <summary>
/// Phase 4 tests: the real API, an isolated pgvector database, the background processing and indexing workers, and the
/// deterministic test AI providers (no network, no model). All documents are fictional.
/// </summary>
public abstract class Phase4TestBase(PostgresServerFixture postgres) : ProcessingTestBase(postgres)
{
    public const string TestSpace = "test/bge-m3/64";

    protected virtual bool AiEnabled => true;
    protected virtual bool IndexingWorkerEnabled => true;
    protected virtual int AssistantRequestsPerMinute => 600;

    protected override void Configure(IWebHostBuilder builder)
    {
        base.Configure(builder);
        builder.UseSetting("Ai:Enabled", AiEnabled ? "true" : "false");
        builder.UseSetting("Ai:AllowTestProviders", "true");
        builder.UseSetting("Ai:Embedding:Provider", AiOptions.TestProvider);
        builder.UseSetting("Ai:Embedding:Dimensions", "64");
        builder.UseSetting("Ai:Embedding:BatchSize", "4");
        builder.UseSetting("Ai:Generation:Provider", AiOptions.TestProvider);
        builder.UseSetting("Ai:Indexing:WorkerEnabled", IndexingWorkerEnabled ? "true" : "false");
        builder.UseSetting("Ai:Indexing:PollIntervalSeconds", "1");
        builder.UseSetting("Ai:Indexing:RetryDelaySeconds", "1");
        builder.UseSetting("Ai:Indexing:LeaseDurationSeconds", "30");
        builder.UseSetting("Ai:Assistant:RequestsPerMinutePerUser", AssistantRequestsPerMinute.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    protected TestEmbeddingProvider Embeddings => Factory.Services.GetRequiredService<TestEmbeddingProvider>();
    protected TestChatProvider Chat => Factory.Services.GetRequiredService<TestChatProvider>();

    protected static byte[] Policy(string title, params string[] paragraphs) =>
        TestDocuments.Docx([DH1(title), DH2("1. Requirements"), .. paragraphs.Select(DP)]);

    /// <summary>Uploads a fictional DOCX policy and waits until it is processed and indexed.</summary>
    protected async Task<DocumentDetailsResponse> IndexedPolicyAsync(HttpClient admin, Guid category, string title, string classification,
        params string[] paragraphs)
    {
        DocumentDetailsResponse document = await UploadAsync(admin, category, Policy(title, paragraphs), $"{Guid.NewGuid():N}.docx", Docx,
            classification, title);
        await WaitForIndexedAsync(document.CurrentVersion!.Id);
        return document;
    }

    protected async Task<EmbeddingJob> WaitForIndexedAsync(Guid versionId, int seconds = 60)
    {
        await WaitForTerminalAsync(versionId, seconds: seconds);
        DateTime deadline = DateTime.UtcNow.AddSeconds(seconds);
        EmbeddingJob? latest = null;
        while (DateTime.UtcNow < deadline)
        {
            latest = await Factory.WithDbAsync(db => db.EmbeddingJobs.AsNoTracking().Where(j => j.DocumentVersionId == versionId)
                .OrderByDescending(j => j.CreatedAtUtc).FirstOrDefaultAsync());
            if (latest is { Status: EmbeddingJobStatus.Completed })
            {
                return latest;
            }

            await Task.Delay(200);
        }

        throw new TimeoutException($"Version {versionId} was not indexed (last job status: {latest?.Status}, {latest?.FailureCode}).");
    }

    protected async Task<EmbeddingJob> WaitForJobStateAsync(Guid versionId, Func<EmbeddingJob, bool> condition, int seconds = 30)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(seconds);
        EmbeddingJob? latest = null;
        while (DateTime.UtcNow < deadline)
        {
            latest = await Factory.WithDbAsync(db => db.EmbeddingJobs.AsNoTracking().Where(j => j.DocumentVersionId == versionId)
                .OrderByDescending(j => j.CreatedAtUtc).FirstOrDefaultAsync());
            if (latest is not null && condition(latest))
            {
                return latest;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"Embedding job of {versionId} did not reach the expected state (last: {latest?.Status}, {latest?.FailureCode}).");
    }

    protected static async Task<ConversationSummaryResponse> ConversationAsync(HttpClient client)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("/api/v1/assistant/conversations", new CreateConversationRequest(null));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.ReadAsync<ConversationSummaryResponse>();
    }

    protected static async Task<AskQuestionResponse> AskAsync(HttpClient client, Guid conversationId, string question)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync($"/api/v1/assistant/conversations/{conversationId}/messages",
            new AskQuestionRequest(question));
        Assert.True(response.IsSuccessStatusCode, $"Ask failed with {(int)response.StatusCode}");
        return await response.ReadAsync<AskQuestionResponse>();
    }

    protected static async Task<AskQuestionResponse> AskNewAsync(HttpClient client, string question) =>
        await AskAsync(client, (await ConversationAsync(client)).Id, question);
}
