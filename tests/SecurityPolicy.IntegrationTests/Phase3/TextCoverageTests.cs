using SecurityPolicy.Application.Processing;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Contracts.Processing;
using SecurityPolicy.Domain.Processing;
using SecurityPolicy.IntegrationTests.Phase2;
using SecurityPolicy.Tests.Shared;

namespace SecurityPolicy.IntegrationTests.Phase3;

/// <summary>
/// A PDF whose body is printed as images completes (its real text stays searchable) but is not presented as fully
/// searchable: the result, the processing list and the warnings report the pages that need OCR.
/// </summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class TextCoverageTests(PostgresServerFixture postgres) : ProcessingTestBase(postgres)
{
    [DockerFact]
    public async Task ImageBodyPublicationIsReportedAsNotFullySearchable()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        DocumentDetailsResponse images = await UploadAsync(admin, category, TestDocuments.ImageBodyPdf(), "image-body.pdf", Pdf, title: "Fictional Image Controls");
        DocumentDetailsResponse text = await UploadAsync(admin, category, PolicyPdf("Orion"), "text.pdf", Pdf, title: "Fictional Text Policy");

        Assert.Equal(ProcessingJobStatus.Completed, (await WaitForTerminalAsync(images.CurrentVersion!.Id)).Status);
        Assert.Equal(ProcessingJobStatus.Completed, (await WaitForTerminalAsync(text.CurrentVersion!.Id)).Status);

        var details = await (await admin.GetAsync($"/api/v1/processing/versions/{images.CurrentVersion.Id}")).ReadAsync<ProcessingVersionDetailsResponse>();
        ProcessingResultResponse result = details.ActiveResult!;
        Assert.Equal([2, 3], result.PagesRequiringOcr);
        Assert.Equal(TextCoverage.ImageBased, result.TextCoverage); // 2 of 4 pages
        Assert.Equal(TextCoverage.ImageBased, details.Summary.TextCoverage);
        Assert.Contains(result.Warnings, w => w.Contains("are not searchable (OCR is disabled in the configuration): 2, 3.", StringComparison.Ordinal));
        Assert.Equal("Disabled", result.OcrStatus);
        Assert.Empty(result.OcrPages!);
        Assert.Contains(result.Warnings, w => w.Contains("Prefer a text-based edition", StringComparison.Ordinal));

        var textDetails = await (await admin.GetAsync($"/api/v1/processing/versions/{text.CurrentVersion.Id}")).ReadAsync<ProcessingVersionDetailsResponse>();
        Assert.Equal(TextCoverage.Full, textDetails.ActiveResult!.TextCoverage);

        var list = await (await admin.GetAsync("/api/v1/processing/versions")).ReadAsync<PagedResponse<ProcessingVersionRowResponse>>();
        Assert.Equal(TextCoverage.ImageBased, Assert.Single(list.Items, r => r.VersionId == images.CurrentVersion.Id).TextCoverage);
        Assert.Equal(TextCoverage.Full, Assert.Single(list.Items, r => r.VersionId == text.CurrentVersion.Id).TextCoverage);
    }
}
