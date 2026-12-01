using System.Net;
using System.Net.Sockets;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using SecurityPolicy.Application.Processing;
using SecurityPolicy.Domain.Processing;
using SecurityPolicy.Infrastructure.Processing;
using SecurityPolicy.Tests.Shared;
using static SecurityPolicy.Tests.Shared.TestDocuments;

namespace SecurityPolicy.UnitTests.Phase3;

public sealed class PdfExtractorTests
{
    private static readonly ExtractionLimits Limits = new(100, 10_000, 1_000_000, 100, 50L * 1024 * 1024);
    private readonly PdfTextExtractor extractor = new();

    private RawExtraction Extract(byte[] pdf, ExtractionLimits? limits = null) => extractor.Extract(pdf, limits ?? Limits, CancellationToken.None);

    [Fact]
    public void ExtractsTextBlocksWithPageNumbersAndHeadings()
    {
        byte[] pdf = Pdf(
            [H1("Password Management Policy"), Body("All employees must use passwords of at least 12 characters.", "Passwords must never be shared with anyone.")],
            [H2("3.2 Password Rotation"), Body("Passwords must be changed every 90 days unless an exception is approved.")]);
        RawExtraction result = Extract(pdf);

        Assert.Equal(2, result.PageCount);
        Assert.Equal("PdfPig", result.Engine);
        Assert.Empty(result.PagesWithoutText);
        RawBlock title = Assert.Single(result.Blocks, b => b.Text.Contains("Password Management Policy", StringComparison.Ordinal));
        Assert.Equal((ContentBlockType.Heading, 1, 1, true), (title.Type, title.HeadingLevel!.Value, title.PageNumber!.Value, title.IsDocumentTitle));
        // One level scale: title 1, section "3" would be 2, so "3.2" is 3.
        RawBlock section = Assert.Single(result.Blocks, b => b.Text.Contains("3.2 Password Rotation", StringComparison.Ordinal));
        Assert.Equal((ContentBlockType.Heading, 3, 2), (section.Type, section.HeadingLevel!.Value, section.PageNumber!.Value));
        RawBlock rotation = Assert.Single(result.Blocks, b => b.Text.Contains("every 90 days", StringComparison.Ordinal));
        Assert.Equal((ContentBlockType.Paragraph, 2), (rotation.Type, rotation.PageNumber!.Value));
        RawBlock body = Assert.Single(result.Blocks, b => b.Text.Contains("at least 12 characters", StringComparison.Ordinal));
        Assert.Contains("never be shared", body.Text, StringComparison.Ordinal); // wrapped lines joined into one block
        Assert.Null(body.ParagraphIndex); // PDF blocks never claim DOCX-style structural indexes
    }

    [Fact]
    public void PreservesNumbersAndPunctuation()
    {
        RawExtraction result = Extract(Pdf([Body("POL-SEC-007 rule 3.2: lock after 15 minutes; 100% (no exceptions).")]));
        Assert.Equal("POL-SEC-007 rule 3.2: lock after 15 minutes; 100% (no exceptions).", Assert.Single(result.Blocks).Text);
    }

    [UnicodeFontFact]
    public void ExtractsUnicodeTextFromEmbeddedTrueTypeFonts()
    {
        // Arabic is drawn the way PDF generators do it: shaped glyphs placed from right to left (visual order).
        RawExtraction result = Extract(UnicodePdf("Café résumé naïve – Übersicht €15", ArabicShaping.ToVisual("سياسة كلمات المرور")));
        string text = TextNormalizer.Normalize(string.Join("\n", result.Blocks.Select(b => b.Text)));
        Assert.Contains("Café résumé naïve – Übersicht €15", text, StringComparison.Ordinal);
        Assert.Contains("سياسة كلمات المرور", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ImageOnlyPdfHasNoBlocksAndIsFlaggedForOcr()
    {
        RawExtraction result = Extract(ImageOnlyPdf(2));
        Assert.Empty(result.Blocks);
        Assert.Equal([1, 2], result.PagesWithoutText);
        Assert.True(result.HasImagesWithoutText);
    }

    [Fact]
    public void MixedPdfKeepsTextAndReportsPagesNeedingOcr()
    {
        RawExtraction result = Extract(MixedPdf("Visitors must sign in at reception."));
        Assert.Contains(result.Blocks, b => b.Text.Contains("sign in at reception", StringComparison.Ordinal) && b.PageNumber == 1);
        Assert.Equal([2], result.PagesWithoutText);
    }

    [Fact]
    public void EncryptedPdfIsRefusedAsPasswordProtected()
    {
        var error = Assert.Throws<DocumentExtractionException>(() => Extract(EncryptedPdf()));
        Assert.Equal(ProcessingFailureCode.PasswordProtected, error.Code);
    }

    [Fact]
    public void CorruptedPdfIsInvalid()
    {
        var error = Assert.Throws<DocumentExtractionException>(() => Extract(CorruptPdf()));
        Assert.Equal(ProcessingFailureCode.InvalidDocument, error.Code);
        Assert.DoesNotContain("not a pdf object graph", error.SafeMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void PageAndCharacterLimitsAreEnforced()
    {
        byte[] threePages = Pdf([Body("Page one.")], [Body("Page two.")], [Body("Page three.")]);
        Assert.Equal(ProcessingFailureCode.ProcessingLimitExceeded,
            Assert.Throws<DocumentExtractionException>(() => Extract(threePages, Limits with { MaximumPages = 2 })).Code);
        Assert.Equal(ProcessingFailureCode.ProcessingLimitExceeded,
            Assert.Throws<DocumentExtractionException>(() => Extract(threePages, Limits with { MaximumCharacters = 12 })).Code);
    }

    [Fact]
    public void CancellationIsHonoured()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => extractor.Extract(Pdf([Body("Text.")]), Limits, cancelled.Token));
    }
}

public sealed class DocxExtractorTests
{
    private static readonly ExtractionLimits Limits = new(100, 10_000, 1_000_000, 100, 50L * 1024 * 1024);
    private readonly DocxTextExtractor extractor = new();

    private RawExtraction Extract(byte[] docx, ExtractionLimits? limits = null) => extractor.Extract(docx, limits ?? Limits, CancellationToken.None);

    [Fact]
    public void ExtractsHeadingsParagraphsListsAndTablesWithStructuralReferences()
    {
        RawExtraction result = Extract(Docx(
            DH1("1 Purpose"),
            DP("This fictional policy defines access control for VirtuThinko test systems."),
            DH2("1.1 Scope"),
            DBullet("Applies to all employees and contractors."),
            DTable(["Control", "Owner"], ["Multi-factor authentication", "IT Security"]),
            DP("Exceptions require written approval.")));

        Assert.Null(result.PageCount);
        Assert.All(result.Blocks, b => Assert.Null(b.PageNumber)); // DOCX has no reliable page numbers
        Assert.Collection(result.Blocks,
            b => Assert.Equal((ContentBlockType.Heading, "1 Purpose", 1, 1), (b.Type, b.Text, b.HeadingLevel!.Value, b.ParagraphIndex!.Value)),
            b => Assert.Equal((ContentBlockType.Paragraph, 2), (b.Type, b.ParagraphIndex!.Value)),
            b => Assert.Equal((ContentBlockType.Heading, "1.1 Scope", 2), (b.Type, b.Text, b.HeadingLevel!.Value)),
            b => Assert.Equal((ContentBlockType.ListItem, "Applies to all employees and contractors."), (b.Type, b.Text)),
            b => Assert.Equal((ContentBlockType.TableRow, "Control | Owner", 1, 1), (b.Type, b.Text, b.TableIndex!.Value, b.RowIndex!.Value)),
            b => Assert.Equal((ContentBlockType.TableRow, "Multi-factor authentication | IT Security", 1, 2), (b.Type, b.Text, b.TableIndex!.Value, b.RowIndex!.Value)),
            b => Assert.Equal((ContentBlockType.Paragraph, 5), (b.Type, b.ParagraphIndex!.Value)));
        Assert.Contains(result.Warnings, w => w.Contains("Automatic list", StringComparison.Ordinal));
    }

    [Fact]
    public void PreservesArabicAndMixedDirectionText()
    {
        const string arabic = "يجب على جميع الموظفين استخدام المصادقة متعددة العوامل (MFA) قبل 2026-12-31.";
        RawExtraction result = Extract(Docx(DH1("سياسة التحكم في الوصول"), DP(arabic)));
        Assert.Equal("سياسة التحكم في الوصول", result.Blocks[0].Text);
        Assert.Equal(arabic, result.Blocks[1].Text);
    }

    [Fact]
    public void EmptyDocumentHasNoBlocks() => Assert.Empty(Extract(Docx()).Blocks);

    [Fact]
    public void CorruptedPackageIsInvalid()
    {
        byte[] corrupt = [.. "PK\u0003\u0004"u8.ToArray(), .. new byte[300]];
        Assert.Equal(ProcessingFailureCode.InvalidDocument, Assert.Throws<DocumentExtractionException>(() => Extract(corrupt)).Code);
    }

    [Fact]
    public void ExternalEntitiesAreNeverResolved()
    {
        string secret = Path.Combine(Path.GetTempPath(), $"spi-xxe-{Guid.NewGuid():N}.txt");
        File.WriteAllText(secret, "TOP-SECRET-MARKER");
        try
        {
            string xml = "<?xml version=\"1.0\"?><!DOCTYPE w:document [<!ENTITY xxe SYSTEM \"" + new Uri(secret).AbsoluteUri + "\">]>" +
                "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:t>&xxe;</w:t></w:r></w:p></w:body></w:document>";
            var error = Assert.Throws<DocumentExtractionException>(() => Extract(RawDocx(xml)));
            Assert.Equal(ProcessingFailureCode.InvalidDocument, error.Code);
            Assert.DoesNotContain("TOP-SECRET-MARKER", error.SafeMessage, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(secret);
        }
    }

    [Fact]
    public void ExternalRelationshipsAreNotFetched()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        string url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/should-not-be-fetched";
        using var stream = new MemoryStream();
        stream.Write(Docx(DP("See the intranet page.")));
        using (WordprocessingDocument document = WordprocessingDocument.Open(stream, true))
        {
            MainDocumentPart main = document.MainDocumentPart!;
            string id = main.AddHyperlinkRelationship(new Uri(url), true).Id;
            main.AddExternalRelationship("http://schemas.openxmlformats.org/officeDocument/2006/relationships/image", new Uri(url + ".png"));
            main.Document!.Body!.Append(new Paragraph(new Hyperlink(new Run(new Text("Intranet link"))) { Id = id }));
            main.Document!.Save();
        }

        RawExtraction result = Extract(stream.ToArray());
        Assert.Contains(result.Blocks, b => b.Text == "Intranet link");
        Thread.Sleep(200);
        Assert.False(listener.Pending(), "The extractor must not contact external relationship targets.");
    }

    [Fact]
    public void ArchiveEntryAndDecompressionLimitsAreEnforced()
    {
        string xml = WordXml("<w:p><w:r><w:t>Text</w:t></w:r></w:p>");
        Assert.Equal(ProcessingFailureCode.ProcessingLimitExceeded,
            Assert.Throws<DocumentExtractionException>(() => Extract(RawDocx(xml, extraEntries: 30), Limits with { MaximumArchiveEntries = 20 })).Code);
        // 3 MiB of zeros compresses to a few KiB: rejected by the expanded-size limit (archive-bomb protection).
        Assert.Equal(ProcessingFailureCode.ProcessingLimitExceeded,
            Assert.Throws<DocumentExtractionException>(() => Extract(RawDocx(xml, paddingBytes: 3 * 1024 * 1024), Limits with { MaximumDecompressedBytes = 2 * 1024 * 1024 })).Code);
        Assert.Equal(ProcessingFailureCode.ProcessingLimitExceeded,
            Assert.Throws<DocumentExtractionException>(() => Extract(RawDocx(xml, paddingBytes: 3 * 1024 * 1024))).Code); // compression ratio
    }

    [Fact]
    public void BlockAndCharacterLimitsAreEnforced()
    {
        byte[] docx = Docx(Enumerable.Range(1, 30).Select(i => DP($"Paragraph number {i}.")).ToArray());
        Assert.Equal(ProcessingFailureCode.ProcessingLimitExceeded,
            Assert.Throws<DocumentExtractionException>(() => Extract(docx, Limits with { MaximumBlocks = 10 })).Code);
        Assert.Equal(ProcessingFailureCode.ProcessingLimitExceeded,
            Assert.Throws<DocumentExtractionException>(() => Extract(docx, Limits with { MaximumCharacters = 100 })).Code);
    }
}

/// <summary>Runs only where a TrueType font with the needed glyphs exists (Windows Arial or DejaVu Sans).</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class UnicodeFontFactAttribute : FactAttribute
{
    public UnicodeFontFactAttribute()
    {
        if (TestDocuments.UnicodeFontPath is null)
        {
            Skip = "No Unicode TrueType font (arial.ttf or DejaVuSans.ttf) is installed to build the test PDF.";
        }
    }
}
