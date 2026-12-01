using SecurityPolicy.Application.Processing;
using SecurityPolicy.Domain.Processing;

namespace SecurityPolicy.UnitTests.Phase3;

internal static class Cp
{
    /// <summary>A code point as a string (keeps invisible characters out of the source file).</summary>
    public static string S(int codePoint) => char.ConvertFromUtf32(codePoint);
}

public sealed class TextNormalizerTests
{
    [Fact]
    public void NormalizesLineEndingsTabsAndRepeatedSpaces()
    {
        Assert.Equal("Line one\nLine two\n\nThird line", TextNormalizer.Normalize("  Line   one  \r\nLine\ttwo\r\rThird line \n"));
    }

    [Fact]
    public void CollapsesBlankLinesButKeepsParagraphBoundaries()
    {
        Assert.Equal("Paragraph A\n\nParagraph B", TextNormalizer.Normalize("Paragraph A\n\n\n   \n\n\nParagraph B"));
        Assert.Equal("Line\nNext", TextNormalizer.Normalize("Line" + Cp.S(0x2028) + "Next"));
    }

    [Fact]
    public void RemovesControlAndInvisibleFormattingCharacters()
    {
        string input = "Pass" + Cp.S(0x00AD) + "word" + Cp.S(0x200B) + Cp.S(0x0007) + " rules" + Cp.S(0x202E) + "!" + Cp.S(0xFEFF);
        Assert.Equal("Password rules!", TextNormalizer.Normalize(input));
    }

    [Fact]
    public void PreservesPolicyNumbersIdentifiersNegationsAndPunctuation()
    {
        const string policy = "3.2 Users must NOT share passwords; exceptions: none (see §4.1, POL-SEC-007, 2026-01-15, ≥ 12 characters, 90%, $500).";
        Assert.Equal(policy, TextNormalizer.Normalize(policy));
    }

    [Fact]
    public void RepeatedContentIsNotRemoved()
    {
        Assert.Equal("Do not share.\nDo not share.", TextNormalizer.Normalize("Do not share.\nDo not share."));
    }

    [Fact]
    public void PreservesArabicTextAndJoinerControls()
    {
        const string arabic = "سياسة كلمات المرور: يجب تغيير كلمة المرور كل 90 يومًا.";
        Assert.Equal(arabic, TextNormalizer.Normalize(arabic));
        string withZwnj = "می" + Cp.S(0x200C) + "خواهم";
        Assert.Equal(withZwnj, TextNormalizer.Normalize(withZwnj));
    }

    [Fact]
    public void MapsPresentationFormsAndLigaturesToBaseLetters()
    {
        Assert.Equal("firewall", TextNormalizer.Normalize(Cp.S(0xFB01) + "rewall"));
        Assert.Equal(Cp.S(0x0644) + Cp.S(0x0627), TextNormalizer.Normalize(Cp.S(0xFEFB))); // lam-alef ligature
        Assert.Equal("x" + Cp.S(0x00B2), TextNormalizer.Normalize("x" + Cp.S(0x00B2))); // superscript kept (no global NFKC)
    }

    [Fact]
    public void AppliesCanonicalCompositionAndNormalizesSpaceSeparators()
    {
        Assert.Equal(Cp.S(0x00E9), TextNormalizer.Normalize("e" + Cp.S(0x0301)));
        Assert.Equal("10 days", TextNormalizer.Normalize("10" + Cp.S(0x00A0) + "days"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \r\n\t ")]
    public void EmptyContentNormalizesToEmpty(string? input) => Assert.Equal(string.Empty, TextNormalizer.Normalize(input));

    [Fact]
    public void InlineNormalizationJoinsLines() =>
        Assert.Equal("3.2 Password Rotation", TextNormalizer.NormalizeInline("3.2 Password\nRotation"));
}

public sealed class TokenEstimatorTests
{
    [Fact]
    public void EstimatesAreDeterministicAndScriptAware()
    {
        const string english = "Users must change passwords every 90 days.";
        int estimate = TokenEstimator.Estimate(english);
        Assert.Equal(estimate, TokenEstimator.Estimate(english));
        Assert.InRange(estimate, 8, 14);
        Assert.Equal(0, TokenEstimator.Estimate("   "));
        // Arabic letters are estimated more densely than Latin letters of the same length.
        Assert.True(TokenEstimator.Estimate("كلماتالمرور") > TokenEstimator.Estimate("abcdefghijk"));
    }
}

public sealed class ContentAssemblerTests
{
    internal static readonly ExtractionLimits Generous = new(1000, 100_000, 10_000_000, 1000, 100L * 1024 * 1024);

    [Fact]
    public void BuildsHeadingHierarchyAndVerifiableOffsets()
    {
        NormalizedContent content = ContentAssembler.Assemble(
        [
            new RawBlock(ContentBlockType.Heading, "1 Purpose", HeadingLevel: 1),
            new RawBlock(ContentBlockType.Paragraph, "This fictional policy protects accounts."),
            new RawBlock(ContentBlockType.Heading, "1.1 Scope", HeadingLevel: 2),
            new RawBlock(ContentBlockType.Paragraph, "  It applies to   every employee.  "),
            new RawBlock(ContentBlockType.Paragraph, " \n "),
            new RawBlock(ContentBlockType.Heading, "2 Rules", HeadingLevel: 1),
            new RawBlock(ContentBlockType.ListItem, "Never share passwords.")
        ], Generous);

        Assert.Equal(6, content.Blocks.Count); // whitespace-only block dropped
        Assert.Equal(Enumerable.Range(0, 6), content.Blocks.Select(b => b.BlockIndex));
        Assert.Equal(["1 Purpose", "1.1 Scope"], content.Blocks[3].HeadingPath);
        Assert.Equal("1.1 Scope", content.Blocks[3].SectionHeading);
        Assert.Equal(["2 Rules"], content.Blocks[5].HeadingPath);
        Assert.Equal("It applies to every employee.", content.Blocks[3].Text);
        Assert.All(content.Blocks, b => Assert.Equal(b.Text, content.Text[b.StartOffset..b.EndOffset]));
        Assert.Equal(string.Join("\n\n", content.Blocks.Select(b => b.Text)), content.Text);
    }

    [Fact]
    public void FailsInsteadOfTruncatingWhenLimitsAreExceeded()
    {
        RawBlock[] blocks = Enumerable.Range(0, 20).Select(i => new RawBlock(ContentBlockType.Paragraph, $"Paragraph {i} text.")).ToArray();
        var characters = Assert.Throws<DocumentExtractionException>(() => ContentAssembler.Assemble(blocks, Generous with { MaximumCharacters = 50 }));
        Assert.Equal(ProcessingFailureCode.ProcessingLimitExceeded, characters.Code);
        var count = Assert.Throws<DocumentExtractionException>(() => ContentAssembler.Assemble(blocks, Generous with { MaximumBlocks = 5 }));
        Assert.Equal(ProcessingFailureCode.ProcessingLimitExceeded, count.Code);
    }
}

public sealed class DocumentChunkerTests
{
    private static readonly ChunkingOptions Small = new(100, 160, 20);

    private static NormalizedContent Content(params RawBlock[] blocks) => ContentAssembler.Assemble(blocks, ContentAssemblerTests.Generous);

    private static string Sentence(int i) => $"Rule {i}: employees must lock their screens and report suspected incidents within 24 hours.";

    private static RawBlock Paragraph(int index, int sentences, int? page = null) =>
        new(ContentBlockType.Paragraph, string.Join(' ', Enumerable.Range(index * 100, sentences).Select(Sentence)), page, ParagraphIndex: index + 1);

    private static void AssertInvariants(NormalizedContent content, IReadOnlyList<ChunkDraft> chunks, ChunkingOptions options)
    {
        Assert.NotEmpty(chunks);
        Assert.Equal(Enumerable.Range(0, chunks.Count), chunks.Select(c => c.ChunkIndex));
        var covered = new bool[content.Text.Length];
        foreach (ChunkDraft chunk in chunks)
        {
            Assert.False(string.IsNullOrWhiteSpace(chunk.Text));
            Assert.Equal(content.Text[chunk.StartOffset..chunk.EndOffset], chunk.Text);
            Assert.InRange(chunk.EstimatedTokenCount, 1, options.MaximumTokens);
            Assert.Equal(TokenEstimator.Estimate(chunk.Text), chunk.EstimatedTokenCount);
            Assert.False(char.IsLowSurrogate(chunk.Text[0]));
            Assert.False(char.IsHighSurrogate(chunk.Text[^1]));
            Assert.Matches("^[0-9a-f]{64}$", chunk.ContentHash);
            for (int i = chunk.StartOffset; i < chunk.EndOffset; i++)
            {
                covered[i] = true;
            }
        }

        // No content loss: every non-whitespace character is in at least one chunk.
        for (int i = 0; i < content.Text.Length; i++)
        {
            Assert.True(covered[i] || char.IsWhiteSpace(content.Text[i]), $"Character at {i} is not covered by any chunk.");
        }
    }

    [Fact]
    public void ShortDocumentProducesOneChunk()
    {
        NormalizedContent content = Content(new RawBlock(ContentBlockType.Heading, "Clean desk", HeadingLevel: 1),
            new RawBlock(ContentBlockType.Paragraph, "Desks must be cleared at the end of each day."));
        IReadOnlyList<ChunkDraft> chunks = DocumentChunker.Chunk(content, new ChunkingOptions(500, 800, 80));
        ChunkDraft chunk = Assert.Single(chunks);
        Assert.Equal(content.Text, chunk.Text);
        Assert.Equal("Clean desk", chunk.SectionHeading);
    }

    [Fact]
    public void LongDocumentRespectsMaximumSizeWithoutLosingContent()
    {
        NormalizedContent content = Content(Enumerable.Range(0, 40).Select(i => Paragraph(i, 4)).ToArray());
        IReadOnlyList<ChunkDraft> chunks = DocumentChunker.Chunk(content, Small);
        Assert.True(chunks.Count > 10);
        AssertInvariants(content, chunks, Small);
    }

    [Fact]
    public void ConsecutiveChunksOverlapWithinTheBudget()
    {
        // Overlap uses whole sentences, so the budget must exceed one sentence (~27 estimated tokens here).
        var options = new ChunkingOptions(200, 320, 60);
        NormalizedContent content = Content(Paragraph(0, 30));
        IReadOnlyList<ChunkDraft> chunks = DocumentChunker.Chunk(content, options);
        Assert.True(chunks.Count >= 3);
        for (int i = 1; i < chunks.Count; i++)
        {
            Assert.True(chunks[i].StartOffset < chunks[i - 1].EndOffset, "Chunks in one section should overlap.");
            Assert.True(chunks[i].StartOffset > chunks[i - 1].StartOffset);
            int overlapTokens = TokenEstimator.Estimate(content.Text.AsSpan(chunks[i].StartOffset, chunks[i - 1].EndOffset - chunks[i].StartOffset));
            Assert.InRange(overlapTokens, 1, options.OverlapTokens);
        }

        AssertInvariants(content, chunks, options);
    }

    [Fact]
    public void ChunkingIsDeterministic()
    {
        NormalizedContent content = Content(Enumerable.Range(0, 15).Select(i => Paragraph(i, 3)).ToArray());
        var first = DocumentChunker.Chunk(content, Small).Select(c => (c.StartOffset, c.EndOffset, c.ContentHash)).ToList();
        var second = DocumentChunker.Chunk(content, Small).Select(c => (c.StartOffset, c.EndOffset, c.ContentHash)).ToList();
        Assert.Equal(first, second);
    }

    [Fact]
    public void LongParagraphsSplitAtSentenceBoundaries()
    {
        NormalizedContent content = Content(Paragraph(0, 40));
        IReadOnlyList<ChunkDraft> chunks = DocumentChunker.Chunk(content, Small);
        Assert.All(chunks, c => Assert.EndsWith(".", c.Text));
        Assert.All(chunks, c => Assert.StartsWith("Rule", c.Text));
        AssertInvariants(content, chunks, Small);
    }

    [Fact]
    public void OverLongWordsAreSplitOnTextElementBoundaries()
    {
        string word = string.Concat(Enumerable.Repeat("x😀é", 1500));
        NormalizedContent content = Content(new RawBlock(ContentBlockType.Paragraph, "Token " + word + " end."));
        IReadOnlyList<ChunkDraft> chunks = DocumentChunker.Chunk(content, Small);
        Assert.True(chunks.Count > 2);
        AssertInvariants(content, chunks, Small);
    }

    [Fact]
    public void HeadingsStartNewChunksAndCarryNoOverlap()
    {
        NormalizedContent content = Content(
            new RawBlock(ContentBlockType.Heading, "1 Access", HeadingLevel: 1), Paragraph(1, 6),
            new RawBlock(ContentBlockType.Heading, "2 Passwords", HeadingLevel: 1), Paragraph(2, 6));
        IReadOnlyList<ChunkDraft> chunks = DocumentChunker.Chunk(content, Small);
        ChunkDraft second = chunks.First(c => c.Text.StartsWith("2 Passwords", StringComparison.Ordinal));
        Assert.Equal("2 Passwords", second.SectionHeading);
        Assert.Equal(["2 Passwords"], second.HeadingPath);
        ChunkDraft previous = chunks[second.ChunkIndex - 1];
        Assert.True(previous.EndOffset <= second.StartOffset, "No overlap across a heading boundary.");
        Assert.DoesNotContain(chunks, c => c.Text.EndsWith("2 Passwords", StringComparison.Ordinal));
        AssertInvariants(content, chunks, Small);
    }

    [Fact]
    public void TinySectionsAreMergedRatherThanFragmented()
    {
        NormalizedContent content = Content(Enumerable.Range(1, 6).SelectMany(i => new[]
        {
            new RawBlock(ContentBlockType.Heading, $"{i} Short section", HeadingLevel: 1),
            new RawBlock(ContentBlockType.Paragraph, "One rule.")
        }).ToArray());
        IReadOnlyList<ChunkDraft> chunks = DocumentChunker.Chunk(content, new ChunkingOptions(500, 800, 80));
        Assert.True(chunks.Count < 6);
        AssertInvariants(content, chunks, new ChunkingOptions(500, 800, 80));
    }

    [Fact]
    public void ChunksCarryPageAndParagraphSourceReferences()
    {
        NormalizedContent pdf = Content(Paragraph(0, 2, page: 3), Paragraph(1, 2, page: 4));
        ChunkDraft pdfChunk = Assert.Single(DocumentChunker.Chunk(pdf, new ChunkingOptions(500, 800, 80)));
        Assert.Equal((3, 4), (pdfChunk.StartPage!.Value, pdfChunk.EndPage!.Value));
        Assert.Equal((0, 1), (pdfChunk.FirstBlockIndex, pdfChunk.LastBlockIndex));

        NormalizedContent docx = Content(Paragraph(11, 1), Paragraph(12, 1), Paragraph(13, 1));
        ChunkDraft docxChunk = Assert.Single(DocumentChunker.Chunk(docx, new ChunkingOptions(500, 800, 80)));
        Assert.Null(docxChunk.StartPage);
        Assert.Equal((12, 14), (docxChunk.FirstParagraphIndex!.Value, docxChunk.LastParagraphIndex!.Value));
    }

    [Fact]
    public void ArabicTextIsChunkedAtArabicSentenceBoundaries()
    {
        string sentences = string.Join(' ', Enumerable.Range(1, 60).Select(i => $"هل يجب تغيير كلمة المرور رقم {i}؟ نعم، يجب تغييرها كل تسعين يومًا."));
        NormalizedContent content = Content(new RawBlock(ContentBlockType.Paragraph, sentences));
        IReadOnlyList<ChunkDraft> chunks = DocumentChunker.Chunk(content, Small);
        Assert.True(chunks.Count > 2);
        Assert.All(chunks, c => Assert.True(c.Text.EndsWith('.') || c.Text.EndsWith('؟')));
        AssertInvariants(content, chunks, Small);
    }

    [Fact]
    public void InvalidOptionsAreRejected()
    {
        NormalizedContent content = Content(new RawBlock(ContentBlockType.Paragraph, "Text."));
        Assert.Throws<ArgumentException>(() => DocumentChunker.Chunk(content, new ChunkingOptions(100, 50, 10)));
        Assert.Throws<ArgumentException>(() => DocumentChunker.Chunk(content, new ChunkingOptions(100, 200, 60)));
    }

    [Fact]
    public void CitationReferencesUseOnlyKnownLocations()
    {
        Assert.Equal("Page 4, Section “3.2 Password Rotation”", CitationFormatter.SourceReference(4, 4, "3.2 Password Rotation", null, null));
        Assert.Equal("Pages 2–3", CitationFormatter.SourceReference(2, 3, null, null, null));
        Assert.Equal("Section “4.1 Access”, Paragraphs 12–15", CitationFormatter.SourceReference(null, null, "4.1 Access", 12, 15));
        Assert.Equal("Document text", CitationFormatter.SourceReference(null, null, null, null, null));
    }
}

public sealed class ProcessingJobStateTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);

    private static DocumentProcessingJob Job(int attempts = 3) =>
        new(Guid.NewGuid(), Guid.NewGuid(), 1, ProcessingTrigger.Upload, attempts, "test-pipeline", null, Now);

    [Fact]
    public void HappyPathMovesThroughStagesToCompleted()
    {
        DocumentProcessingJob job = Job();
        Guid lease = Guid.NewGuid();
        job.Claim("worker", lease, Now.AddMinutes(2), Now);
        Assert.Equal((ProcessingJobStatus.Processing, ProcessingStage.Validating, 1), (job.Status, job.Stage, job.AttemptCount));
        job.AdvanceTo(ProcessingStage.Extracting, lease, Now);
        Assert.Throws<InvalidProcessingTransitionException>(() => job.AdvanceTo(ProcessingStage.Validating, lease, Now));
        Guid result = Guid.NewGuid();
        job.Complete(result, lease, Now.AddSeconds(5));
        Assert.Equal((ProcessingJobStatus.Completed, ProcessingStage.Completed, result), (job.Status, job.Stage, job.ResultId!.Value));
        Assert.Null(job.LeaseToken);
        Assert.Throws<InvalidProcessingTransitionException>(() => job.Cancel(Now));
    }

    [Fact]
    public void RetryableFailureRequeuesUntilAttemptsAreExhausted()
    {
        DocumentProcessingJob job = Job(attempts: 2);
        Guid first = Guid.NewGuid();
        job.Claim("w", first, Now.AddMinutes(2), Now);
        job.Fail(ProcessingFailureCode.DatabaseFailure, "Database error.", Now.AddSeconds(30), first, Now);
        Assert.Equal((ProcessingJobStatus.Pending, ProcessingStage.Waiting), (job.Status, job.Stage));
        Assert.Equal(Now.AddSeconds(30), job.AvailableAtUtc);
        Assert.Null(job.LeaseToken);
        Assert.Throws<InvalidProcessingTransitionException>(() => job.Claim("w", Guid.NewGuid(), Now.AddMinutes(2), Now)); // not yet available

        Guid second = Guid.NewGuid();
        job.Claim("w", second, Now.AddMinutes(3), Now.AddSeconds(31));
        job.Fail(ProcessingFailureCode.DatabaseFailure, "Database error.", Now.AddMinutes(1), second, Now.AddSeconds(40));
        Assert.Equal((ProcessingJobStatus.Failed, 2), (job.Status, job.AttemptCount));
    }

    [Theory]
    [InlineData(ProcessingFailureCode.InvalidDocument)]
    [InlineData(ProcessingFailureCode.PasswordProtected)]
    [InlineData(ProcessingFailureCode.IntegrityCheckFailed)]
    [InlineData(ProcessingFailureCode.ProcessingLimitExceeded)]
    public void PermanentFailuresAreNeverRetried(ProcessingFailureCode code)
    {
        DocumentProcessingJob job = Job();
        Guid lease = Guid.NewGuid();
        job.Claim("w", lease, Now.AddMinutes(2), Now);
        job.Fail(code, "Permanent.", Now.AddSeconds(30), lease, Now);
        Assert.Equal((ProcessingJobStatus.Failed, 1), (job.Status, job.AttemptCount));
    }

    [Fact]
    public void OcrRequiredIsTerminal()
    {
        DocumentProcessingJob job = Job();
        Guid lease = Guid.NewGuid();
        job.Claim("w", lease, Now.AddMinutes(2), Now);
        job.RequireOcr("Scanned.", lease, Now);
        Assert.Equal((ProcessingJobStatus.RequiresOcr, ProcessingFailureCode.RequiresOcr), (job.Status, job.FailureCode!.Value));
        Assert.True(job.IsTerminal);
    }

    [Fact]
    public void StaleOrExpiredLeasesCannotChangeTheJob()
    {
        DocumentProcessingJob job = Job();
        Guid lease = Guid.NewGuid();
        job.Claim("w", lease, Now.AddMinutes(2), Now);
        Assert.Throws<InvalidProcessingTransitionException>(() => job.Complete(Guid.NewGuid(), Guid.NewGuid(), Now));
        Assert.Throws<InvalidProcessingTransitionException>(() => job.Complete(Guid.NewGuid(), lease, Now.AddMinutes(3)));
        Assert.Equal(ProcessingJobStatus.Processing, job.Status);
    }

    [Fact]
    public void AbandonedJobsAreRecoveredOrFailedWhenAttemptsAreUsed()
    {
        DocumentProcessingJob job = Job(attempts: 2);
        job.Claim("w", Guid.NewGuid(), Now.AddMinutes(2), Now);
        Assert.Throws<InvalidProcessingTransitionException>(() => job.RecoverAbandoned(Now, Now.AddMinutes(1))); // lease still valid
        job.RecoverAbandoned(Now.AddMinutes(3), Now.AddMinutes(2));
        Assert.Equal((ProcessingJobStatus.Pending, ProcessingFailureCode.ProcessingInterrupted), (job.Status, job.FailureCode!.Value));

        job.Claim("w", Guid.NewGuid(), Now.AddMinutes(5), Now.AddMinutes(3));
        job.RecoverAbandoned(Now.AddMinutes(6), Now.AddMinutes(6));
        Assert.Equal(ProcessingJobStatus.Failed, job.Status);
    }

    [Fact]
    public void OnlyPendingJobsCanBeCancelled()
    {
        DocumentProcessingJob pending = Job();
        pending.Cancel(Now);
        Assert.Equal(ProcessingJobStatus.Cancelled, pending.Status);

        DocumentProcessingJob running = Job();
        running.Claim("w", Guid.NewGuid(), Now.AddMinutes(2), Now);
        Assert.Throws<InvalidProcessingTransitionException>(() => running.Cancel(Now));
    }
}

public sealed class ProcessingOptionsTests
{
    private static bool Valid(DocumentProcessingOptions options) => new DocumentProcessingOptionsValidator().Validate(null, options).Succeeded;

    [Fact]
    public void DefaultsAreValid() => Assert.True(Valid(new DocumentProcessingOptions()));

    [Fact]
    public void UnsafeValuesAreRejected()
    {
        Assert.False(Valid(new DocumentProcessingOptions { ChunkMaximumTokens = 100, ChunkTargetTokens = 500 }));
        Assert.False(Valid(new DocumentProcessingOptions { ChunkOverlapTokens = 300 }));
        Assert.False(Valid(new DocumentProcessingOptions { MaximumConcurrentJobs = 0 }));
        Assert.False(Valid(new DocumentProcessingOptions { MaximumAttempts = 0 }));
        Assert.False(Valid(new DocumentProcessingOptions { PollIntervalSeconds = 0 }));
        Assert.False(Valid(new DocumentProcessingOptions { ExtractionTimeoutSeconds = 0 }));
        Assert.False(Valid(new DocumentProcessingOptions { PipelineVersion = " " }));
    }
}
