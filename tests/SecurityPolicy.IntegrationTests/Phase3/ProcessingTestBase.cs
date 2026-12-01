using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SecurityPolicy.Application.Processing;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Domain.Processing;
using SecurityPolicy.IntegrationTests.Phase2;
using SecurityPolicy.Tests.Shared;

namespace SecurityPolicy.IntegrationTests.Phase3;

/// <summary>Helpers shared by the Phase 3 tests. Every document is fictional and generated in memory.</summary>
public abstract class ProcessingTestBase(PostgresServerFixture postgres) : Phase2Test(postgres)
{
    public const string Pdf = "application/pdf";
    public const string Docx = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    /// <summary>Whether the background worker runs in this test class.</summary>
    protected virtual bool WorkerEnabled => true;

    protected override void Configure(IWebHostBuilder builder)
    {
        builder.UseSetting("DocumentProcessing:Enabled", WorkerEnabled ? "true" : "false");
        builder.UseSetting("DocumentProcessing:RetryDelaySeconds", "1");
    }

    protected static byte[] PolicyPdf(string marker = "Fictional") => TestDocuments.Pdf(
        [TestDocuments.H1($"{marker} Password Management Policy"),
         TestDocuments.Body("All employees must use passwords of at least 12 characters.", "Passwords must never be shared with anyone."),
         TestDocuments.H2("2.1 Multi-factor authentication"),
         TestDocuments.Body("Multi-factor authentication is mandatory for remote access.")],
        [TestDocuments.H2("3.2 Password Rotation"),
         TestDocuments.Body("Passwords must be changed every 90 days unless an exception is approved.")]);

    protected static byte[] PolicyDocx(string marker = "Fictional") => TestDocuments.Docx(
        TestDocuments.DH1($"{marker} Access Control Policy"),
        TestDocuments.DP("This fictional policy defines access control for VirtuThinko test systems."),
        TestDocuments.DH2("4.1 Account provisioning"),
        TestDocuments.DBullet("Accounts are created only after manager approval."),
        TestDocuments.DTable(["Control", "Owner"], ["Quarterly access review", "IT Security"]),
        TestDocuments.DP("Exceptions require written approval from the security officer."));

    protected static async Task<Guid> CategoryAsync(HttpClient admin, string name = "Security policies")
    {
        using HttpResponseMessage response = await admin.PostAsJsonAsync("/api/v1/categories", new CategoryRequest(name, null));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.ReadAsync<CategoryResponse>()).Id;
    }

    protected static async Task<DocumentDetailsResponse> UploadAsync(HttpClient admin, Guid category, byte[] content, string fileName,
        string contentType, string classification = "Internal", string? title = null)
    {
        using HttpResponseMessage response = await admin.PostAsync("/api/v1/documents", SampleFiles.Upload(content, fileName, contentType,
            ("Title", title ?? Path.GetFileNameWithoutExtension(fileName)), ("CategoryId", category.ToString()), ("Classification", classification)));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.ReadAsync<DocumentDetailsResponse>();
    }

    protected static async Task<DocumentDetailsResponse> UploadVersionAsync(HttpClient admin, Guid documentId, byte[] content, string fileName, string contentType)
    {
        using HttpResponseMessage response = await admin.PostAsync($"/api/v1/documents/{documentId}/versions", SampleFiles.Upload(content, fileName, contentType));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.ReadAsync<DocumentDetailsResponse>();
    }

    /// <summary>Waits until the newest job of a version satisfies the condition (the worker runs in the background).</summary>
    protected async Task<DocumentProcessingJob> WaitForJobAsync(Guid versionId, Func<DocumentProcessingJob, bool> condition, int seconds = 30)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(seconds);
        DocumentProcessingJob? latest = null;
        while (DateTime.UtcNow < deadline)
        {
            latest = await Factory.WithDbAsync(db => db.ProcessingJobs.AsNoTracking().Where(j => j.DocumentVersionId == versionId)
                .OrderByDescending(j => j.Generation).FirstOrDefaultAsync());
            if (latest is not null && condition(latest))
            {
                return latest;
            }

            await Task.Delay(200);
        }

        throw new TimeoutException($"Processing job for version {versionId} did not reach the expected state (last: {latest?.Status}, {latest?.FailureCode}).");
    }

    protected Task<DocumentProcessingJob> WaitForTerminalAsync(Guid versionId, int generation = 1, int seconds = 30) =>
        WaitForJobAsync(versionId, j => j.Generation == generation && j.IsTerminal, seconds);

    protected async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using AsyncServiceScope scope = Factory.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }

    protected Task<ClaimedJob?> ClaimAsync(string worker = "test-worker") =>
        InScopeAsync(sp => sp.GetRequiredService<IProcessingJobQueue>().ClaimNextAsync(worker, CancellationToken.None));

    protected Task<ProcessingOutcome> ProcessAsync(ClaimedJob job) =>
        InScopeAsync(sp => sp.GetRequiredService<IDocumentProcessor>().ProcessAsync(job, CancellationToken.None));

    protected Task ExpireLeaseAsync(Guid jobId) =>
        Factory.WithDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE \"DocumentProcessingJobs\" SET \"LeaseExpiresAtUtc\" = now() - interval '1 minute' WHERE \"Id\" = {jobId}"));
}
