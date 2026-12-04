using SecurityPolicy.Application.Processing;
using SecurityPolicy.Domain.Processing;
using SecurityPolicy.Infrastructure.Processing;
using SecurityPolicy.Tests.Shared;

namespace SecurityPolicy.UnitTests.Phase3;

/// <summary>
/// Pipeline 2.3 (real-world finding): pages whose body is printed as images, with only running headers and footers as
/// text, are flagged as requiring OCR, so a result is no longer presented as fully searchable. Before, only pages with
/// no text at all were flagged.
/// </summary>
public sealed class ImageTextPageTests
{
    private static readonly ExtractionLimits Limits = new(100, 10_000, 1_000_000, 100, 50L * 1024 * 1024);

    [Fact]
    public void PagesWhoseBodyIsImagesAreFlaggedButTextPagesWithALogoAreNot()
    {
        RawExtraction result = new PdfTextExtractor().Extract(TestDocuments.ImageBodyPdf(), Limits, CancellationToken.None);

        Assert.Equal([2, 3], result.PagesWithoutText); // one large picture; many image fragments
        Assert.Contains(result.Blocks, b => b.PageNumber == 1 && b.Text.Contains("lock their screens", StringComparison.Ordinal));
        Assert.Contains(result.Blocks, b => b.PageNumber == 4 && b.Text.Contains("escorted", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(10, 0, TextCoverage.Full)]
    [InlineData(32, 1, TextCoverage.Partial)]
    [InlineData(41, 20, TextCoverage.Partial)]
    [InlineData(41, 35, TextCoverage.ImageBased)]
    [InlineData(4, 2, TextCoverage.ImageBased)]
    [InlineData(null, 0, TextCoverage.Full)] // Word documents have no pages
    public void CoverageIsClassifiedFromTheShareOfPagesRequiringOcr(int? pages, int ocrPages, string expected) =>
        Assert.Equal(expected, TextCoverage.Classify(pages, ocrPages));
}
