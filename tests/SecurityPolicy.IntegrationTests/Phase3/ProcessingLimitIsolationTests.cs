using Microsoft.AspNetCore.Hosting;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Domain.Processing;
using SecurityPolicy.IntegrationTests.Phase2;
using SecurityPolicy.Tests.Shared;
using static SecurityPolicy.Tests.Shared.TestDocuments;

namespace SecurityPolicy.IntegrationTests.Phase3;

/// <summary>
/// A document that exceeds a processing limit fails on its own: permanently (no retries), with a safe message, nothing
/// published — and the background worker keeps processing the documents queued before and after it.
/// (Real-world dataset finding: NIST SP 800-53A Rev. 5 exceeded the 20,000-block limit.)
/// </summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class ProcessingLimitIsolationTests(PostgresServerFixture postgres) : ProcessingTestBase(postgres)
{
    protected override void Configure(IWebHostBuilder builder)
    {
        base.Configure(builder);
        builder.UseSetting("DocumentProcessing:MaximumContentBlocks", "20");
        builder.UseSetting("DocumentProcessing:MaximumConcurrentJobs", "1"); // one worker slot: the failure must not stall the queue
    }

    [DockerFact]
    public async Task ADocumentOverTheBlockLimitFailsAloneAndTheWorkerContinues()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        byte[] small = TestDocuments.Docx(DH1("Fictional Small Policy"), DP("Visitors must sign in at reception."));
        byte[] large = TestDocuments.Docx([DH1("Fictional Large Standard"), .. Enumerable.Range(1, 60).Select(i => DP($"Fictional requirement number {i} applies to every system."))]);

        DocumentDetailsResponse before = await UploadAsync(admin, category, small, "before.docx", Docx, title: "Fictional Before");
        DocumentDetailsResponse oversized = await UploadAsync(admin, category, large, "large.docx", Docx, title: "Fictional Large Standard");
        DocumentDetailsResponse after = await UploadAsync(admin, category, small, "after.docx", Docx, title: "Fictional After");

        DocumentProcessingJob failed = await WaitForTerminalAsync(oversized.CurrentVersion!.Id);
        Assert.Equal(ProcessingJobStatus.Failed, failed.Status);
        Assert.Equal(ProcessingFailureCode.ProcessingLimitExceeded, failed.FailureCode);
        Assert.Equal(1, failed.AttemptCount); // a limit is not a transient error: no pointless retries
        Assert.Contains("Nothing was published", failed.SafeFailureMessage!, StringComparison.Ordinal);
        Assert.Null(failed.ResultId);

        Assert.Equal(ProcessingJobStatus.Completed, (await WaitForTerminalAsync(before.CurrentVersion!.Id)).Status);
        Assert.Equal(ProcessingJobStatus.Completed, (await WaitForTerminalAsync(after.CurrentVersion!.Id)).Status);

        // The worker is still alive: a document uploaded after the failure is processed too.
        DocumentDetailsResponse later = await UploadAsync(admin, category, small, "later.docx", Docx, title: "Fictional Later");
        Assert.Equal(ProcessingJobStatus.Completed, (await WaitForTerminalAsync(later.CurrentVersion!.Id)).Status);
    }
}
