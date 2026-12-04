using SecurityPolicy.Application.Processing;
using SecurityPolicy.Domain.Processing;
using SecurityPolicy.Infrastructure.Processing;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace SecurityPolicy.UnitTests.Phase3;

/// <summary>
/// Real-world finding (pipeline 2.2): RFC Editor PDFs draw some words (URLs, references, italic titles) letter by
/// letter from right to left. The word extractor kept that drawing order, so the stored text read "koobdnaH". Words are
/// now put back in visual order; ordinary left-to-right drawing is unchanged.
/// </summary>
public sealed class RightToLeftDrawnWordTests
{
    private static readonly ExtractionLimits Limits = new(100, 10_000, 1_000_000, 100, 50L * 1024 * 1024);

    private static byte[] PdfWithWordDrawnBackwards(string before, string word, string after)
    {
        var builder = new PdfDocumentBuilder();
        PdfDocumentBuilder.AddedFont font = builder.AddStandard14Font(Standard14Font.Helvetica);
        PdfPageBuilder page = builder.AddPage(PageSize.A4);
        IReadOnlyList<Letter> first = page.AddText(before, 11, new PdfPoint(60, 700), font);
        double x = first[^1].EndBaseLine.X + 3;
        IReadOnlyList<Letter> layout = page.MeasureText(word, 11, new PdfPoint(x, 700), font);
        for (int i = word.Length - 1; i >= 0; i--) // same positions, drawn from the last letter to the first
        {
            page.AddText(word[i].ToString(), 11, new PdfPoint(layout[i].StartBaseLine.X, 700), font);
        }

        page.AddText(after, 11, new PdfPoint(layout[^1].EndBaseLine.X + 3, 700), font);
        return builder.Build();
    }

    [Fact]
    public void AWordDrawnRightToLeftIsStoredInReadingOrder()
    {
        RawExtraction result = new PdfTextExtractor().Extract(PdfWithWordDrawnBackwards("Fictional Site Security", "Handbook", "applies to all staff."),
            Limits, CancellationToken.None);

        string text = string.Join(' ', result.Blocks.Select(b => b.Text));
        Assert.Contains("Handbook", text, StringComparison.Ordinal);
        Assert.DoesNotContain("koobdnaH", text, StringComparison.Ordinal);
        Assert.Contains("Fictional Site Security", text, StringComparison.Ordinal);
    }
}
