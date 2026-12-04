using SecurityPolicy.Application.Processing;
using SecurityPolicy.Infrastructure.Processing;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace SecurityPolicy.UnitTests.Phase3;

/// <summary>
/// Pipeline 2.3 (real-world finding): front-matter roman page numbers ("iv") and appendix page labels ("G-1") in the
/// page margin were kept as text, so a chunk ending at the bottom of a page picked up the next label and its end page
/// was overstated by one. They are now page furniture; the same strings in the body text are kept.
/// </summary>
public sealed class PageLabelTests
{
    private static readonly ExtractionLimits Limits = new(100, 10_000, 1_000_000, 100, 50L * 1024 * 1024);

    private static byte[] Pdf(params (string Body, string Footer)[] pages)
    {
        var builder = new PdfDocumentBuilder();
        PdfDocumentBuilder.AddedFont font = builder.AddStandard14Font(Standard14Font.Helvetica);
        foreach ((string body, string footer) in pages)
        {
            PdfPageBuilder page = builder.AddPage(PageSize.A4);
            page.AddText(body, 11, new PdfPoint(60, 700), font);
            page.AddText(footer, 9, new PdfPoint(290, 20), font); // bottom margin
        }

        return builder.Build();
    }

    [Fact]
    public void RomanAndSectionPrefixedPageLabelsInTheMarginAreRemoved()
    {
        RawExtraction result = new PdfTextExtractor().Extract(Pdf(
                ("Fictional acknowledgements for the review team.", "iv"),
                ("Fictional control AC-2 requires account reviews and G-1 is an appendix label.", "v"),
                ("Fictional appendix text about personnel resources.", "G-1"),
                ("Fictional acronym list for the appendix.", "ES-2")),
            Limits, CancellationToken.None);

        string[] texts = [.. result.Blocks.Select(b => b.Text.Trim())];
        Assert.DoesNotContain("iv", texts);
        Assert.DoesNotContain("v", texts);
        Assert.DoesNotContain("G-1", texts);
        Assert.DoesNotContain("ES-2", texts);
        Assert.Contains(result.Blocks, b => b.Text.Contains("AC-2 requires account reviews and G-1", StringComparison.Ordinal)); // body text kept
        Assert.Equal(4, result.Blocks.Count);
    }
}
