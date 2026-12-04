using SecurityPolicy.Application.Processing;
using SecurityPolicy.Domain.Processing;

namespace SecurityPolicy.UnitTests.Phase3;

/// <summary>OCR text is merged next to the file text with provenance, without duplicates, furniture or unreliable lines.</summary>
public sealed class OcrMergeTests
{
    private static readonly OcrOptions Options = new() { MinimumLineConfidence = 50, LowConfidenceThreshold = 75 };

    private static RawExtraction Raw(int pageCount, int[] needOcr, params RawBlock[] blocks) =>
        new("PdfPig", "0.1", pageCount, blocks, [], needOcr, needOcr.Length > 0);

    private static OcrLine Line(string text, double confidence = 90, double top = 0.3, int block = 1, int paragraph = 1) =>
        new(text, confidence, block, paragraph, 0.1, top, 0.9, top + 0.02);

    private static OcrEngineResult Engine(params OcrPageResult[] pages) => new("Tesseract test", pages, OcrFailureKind.None, 1200);

    [Fact]
    public void BodyTextIsAddedWithProvenanceAfterTheFileTextOfItsPage()
    {
        RawExtraction raw = Raw(3, [2],
            new RawBlock(ContentBlockType.Heading, "Fictional Controls", 1, 1),
            new RawBlock(ContentBlockType.Paragraph, "Fictional Agency Cybersecurity Controls", 2),
            new RawBlock(ContentBlockType.Paragraph, "Page three text from the file.", 3));
        OcrEngineResult result = Engine(new OcrPageResult(2, [
            Line("Staff must lock their screens", top: 0.3),
            Line("when they leave their desks.", top: 0.33),
            Line("Removable media must be encrypted.", top: 0.5, paragraph: 2)], 90, 4000));

        OcrMerge.Outcome outcome = OcrMerge.Merge(raw, [2], result, Options);

        Assert.Equal(["Fictional Controls", "Fictional Agency Cybersecurity Controls",
            "Staff must lock their screens when they leave their desks.", "Removable media must be encrypted.",
            "Page three text from the file."], outcome.Extraction.Blocks.Select(b => b.Text));
        Assert.All(outcome.Extraction.Blocks.Where(b => b.PageNumber == 2).Skip(1), b => Assert.Equal(90, b.OcrConfidence));
        Assert.Null(outcome.Extraction.Blocks[0].OcrConfidence); // file text keeps no OCR provenance
        Assert.Equal(OcrStatus.Completed, outcome.Summary.Status);
        Assert.Equal([2], outcome.Summary.Pages);
        Assert.Equal(90.0, outcome.Summary.MeanConfidence);
        Assert.Contains(outcome.Warnings, w => w.Contains("recognized by OCR (pages 2)", StringComparison.Ordinal));
    }

    [Fact]
    public void HeadersFootersUnreliableNoiseAndDuplicatesAreDropped()
    {
        RawExtraction raw = Raw(1, [1], new RawBlock(ContentBlockType.Paragraph, "Fictional Agency Cybersecurity Controls Version 2", 1));
        OcrEngineResult result = Engine(new OcrPageResult(1, [
            Line("Fictional Agency Cybersecurity Controls", top: 0.02),     // running header band
            Line("12", top: 0.96),                                          // page number band
            Line("Fictional Agency Cybersecurity Controls Version 2"),      // already in the file text
            Line("©-©-0-١ |", confidence: 80, top: 0.4),                     // fewer than two letters
            Line("Garbled recognition output here", confidence: 31, top: 0.45), // below the confidence threshold
            Line("Visitors must be escorted at all times.", top: 0.5)], 70, 3000));

        OcrMerge.Outcome outcome = OcrMerge.Merge(raw, [1], result, Options);

        RawBlock ocr = Assert.Single(outcome.Extraction.Blocks, b => b.OcrConfidence is not null);
        Assert.Equal("Visitors must be escorted at all times.", ocr.Text);
        Assert.Equal(2, outcome.Extraction.Blocks.Count);
    }

    [Fact]
    public void FullyScannedDocumentsGetTheirTextFromOcrInPageOrder()
    {
        RawExtraction raw = Raw(2, [1, 2]);
        OcrEngineResult result = Engine(
            new OcrPageResult(2, [Line("Second page of the scanned fictional policy.")], 88, 4000),
            new OcrPageResult(1, [Line("First page of the scanned fictional policy.")], 92, 4000));

        OcrMerge.Outcome outcome = OcrMerge.Merge(raw, [1, 2], result, Options);

        Assert.Equal([1, 2], outcome.Extraction.Blocks.Select(b => b.PageNumber!.Value));
        Assert.Equal(OcrStatus.Completed, outcome.Summary.Status);
    }

    [Fact]
    public void FailuresLimitsAndLowConfidenceAreReportedNotHidden()
    {
        RawExtraction raw = Raw(5, [1, 2, 3, 4]);
        OcrEngineResult result = new("Tesseract test", [
            new OcrPageResult(1, [Line("Readable fictional text on page one.", confidence: 60)], 60, 4000),
            new OcrPageResult(2, [], 0, 4000, Error: "InvalidOperationException"),
            new OcrPageResult(3, [Line("ok", confidence: 95)], 95, 4000)], OcrFailureKind.Timeout, 9000);

        OcrMerge.Outcome outcome = OcrMerge.Merge(raw, [1, 2, 3], result, Options); // page 4 over the page limit

        Assert.Equal(OcrStatus.Partial, outcome.Summary.Status);
        Assert.Equal([1], outcome.Summary.Pages);
        Assert.Contains(outcome.Warnings, w => w.Contains("exceeded its time limit", StringComparison.Ordinal));
        Assert.Contains(outcome.Warnings, w => w.Contains("Only the first 3 of 4 pages", StringComparison.Ordinal));
        Assert.Contains(outcome.Warnings, w => w.Contains("no usable text on 2 page(s) (images without text, or text below the confidence threshold): 2, 3", StringComparison.Ordinal));
        Assert.Contains(outcome.Warnings, w => w.Contains("Low OCR confidence (below 75) on page(s) 1", StringComparison.Ordinal));
    }

    [Fact]
    public void NoUsableTextMeansFailedAndUnavailableEnginesAreDistinguished()
    {
        RawExtraction raw = Raw(1, [1]);
        Assert.Equal(OcrStatus.NoTextFound, OcrMerge.Merge(raw, [1], Engine(new OcrPageResult(1, [], 0, 10)), Options).Summary.Status); // a photo: no text
        Assert.Equal(OcrStatus.Failed, OcrMerge.Merge(raw, [1], Engine(new OcrPageResult(1, [], 0, 10, Error: "AccessViolationException")), Options).Summary.Status);
        Assert.Equal(OcrStatus.Failed, OcrMerge.Merge(raw, [1], new OcrEngineResult("Tesseract", [], OcrFailureKind.MemoryLimit, 10), Options).Summary.Status);
        Assert.Equal(OcrStatus.Unavailable,
            OcrMerge.Merge(raw, [1], new OcrEngineResult("Tesseract", [], OcrFailureKind.Unavailable, 0), Options).Summary.Status);
        Assert.Equal(OcrStatus.Disabled, OcrMerge.NotRun(OcrStatus.Disabled).Status);
    }

    [Fact]
    public void OcrOptionsAreValidated()
    {
        var errors = new List<string>();
        new OcrOptions { Dpi = 50, MaximumWorkerMemoryMiB = 10, Languages = "eng; rm -rf" }.Validate(errors);
        Assert.Equal(3, errors.Count);
        errors.Clear();
        new OcrOptions().Validate(errors);
        Assert.Empty(errors);
    }
}
