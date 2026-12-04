using DocumentFormat.OpenXml.Wordprocessing;
using SecurityPolicy.Application.Processing;
using SecurityPolicy.Domain.Processing;
using SecurityPolicy.Infrastructure.Processing;
using SecurityPolicy.Tests.Shared;
using static SecurityPolicy.Tests.Shared.PolicyFixtures;

namespace SecurityPolicy.UnitTests.Phase3;

/// <summary>Shared helpers for the Phase 3 refinement (pipeline 2.0) tests.</summary>
internal static class Pipeline
{
    public static readonly ExtractionLimits Limits = new(100, 10_000, 1_000_000, 100, 50L * 1024 * 1024);

    /// <summary>The configured defaults: target 500, maximum 800, overlap 80, minimum 12 estimated tokens.</summary>
    public static readonly ChunkingOptions Defaults = new DocumentProcessingOptions().Chunking;

    public static RawExtraction Pdf(byte[] pdf) => new PdfTextExtractor().Extract(pdf, Limits, CancellationToken.None);

    public static RawExtraction Docx(byte[] docx) => new DocxTextExtractor().Extract(docx, Limits, CancellationToken.None);

    public static (NormalizedContent Content, IReadOnlyList<ChunkDraft> Chunks) Run(RawExtraction raw, ChunkingOptions? options = null)
    {
        NormalizedContent content = ContentAssembler.Assemble(raw.Blocks, Limits);
        return (content, DocumentChunker.Chunk(content, options ?? Defaults));
    }

    public static (NormalizedContent Content, IReadOnlyList<ChunkDraft> Chunks) Run(ChunkingOptions options, params RawBlock[] blocks)
    {
        NormalizedContent content = ContentAssembler.Assemble(blocks, Limits);
        return (content, DocumentChunker.Chunk(content, options));
    }

    public static (NormalizedContent Content, IReadOnlyList<ChunkDraft> Chunks) Fixture(string name) => name switch
    {
        "password-pdf" => Run(Pdf(PasswordPolicyPdf())),
        "remote-access-pdf" => Run(Pdf(RemoteAccessStandardPdf())),
        "access-control-docx" => Run(Docx(AccessControlPolicyDocx())),
        "data-classification-docx" => Run(Docx(DataClassificationPolicyDocx())),
        "arabic-docx" => Run(Docx(ArabicPolicyDocx())),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    public static string Reference(ChunkDraft c) =>
        CitationFormatter.SourceReference(c.StartPage, c.EndPage, c.SectionHeading, c.FirstParagraphIndex, c.LastParagraphIndex, c.Structure);

    public static NormalizedBlock Block(NormalizedContent content, string text) =>
        Assert.Single(content.Blocks, b => b.Text == text);

    /// <summary>The chunk whose own (non-overlap) content contains the start of <paramref name="block"/>.</summary>
    public static ChunkDraft ChunkOf(IReadOnlyList<ChunkDraft> chunks, NormalizedBlock block) =>
        chunks.First(c => c.Structure.ContentStartOffset <= block.StartOffset && block.StartOffset < c.EndOffset);

    /// <summary>
    /// Every guarantee of the chunker: exact offsets and hashes, size limits, no content loss, overlap only inside a
    /// section, and complete section citations (every section with new text in a chunk is listed, in reading order,
    /// with its exact span).
    /// </summary>
    public static void AssertInvariants(NormalizedContent content, IReadOnlyList<ChunkDraft> chunks, ChunkingOptions options)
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
            Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(chunk.Text))), chunk.ContentHash);
            for (int i = chunk.StartOffset; i < chunk.EndOffset; i++)
            {
                covered[i] = true;
            }

            ChunkStructure structure = chunk.Structure;
            Assert.InRange(structure.ContentStartOffset, chunk.StartOffset, chunk.EndOffset - 1);
            Assert.NotEmpty(structure.Sections);
            Assert.Equal(chunk.StartOffset, structure.Sections[0].StartOffset);
            Assert.Equal(chunk.EndOffset, structure.Sections[^1].EndOffset);
            for (int i = 0; i < structure.Sections.Count; i++)
            {
                ChunkSection s = structure.Sections[i];
                Assert.True(s.EndOffset > s.StartOffset);
                Assert.False(string.IsNullOrWhiteSpace(content.Text[s.StartOffset..s.EndOffset]));
                Assert.InRange(s.FirstBlockIndex, chunk.FirstBlockIndex, chunk.LastBlockIndex);
                Assert.InRange(s.LastBlockIndex, s.FirstBlockIndex, chunk.LastBlockIndex);
                Assert.Equal(s.HeadingBlockIndex is { } h ? content.Blocks[h].HeadingPath : [], s.HeadingPath);
                Assert.True(s.SectionEndBlockIndex > s.LastBlockIndex);
                if (i > 0)
                {
                    Assert.True(structure.Sections[i - 1].EndOffset < s.StartOffset, "Sections are listed in reading order without overlap.");
                }
            }

            ChunkSection primary = structure.Sections[structure.PrimarySectionIndex];
            Assert.False(primary.IsOverlapOnly);
            Assert.Equal(primary.Heading, chunk.SectionHeading);

            // Completeness: the section of every block with new text in the chunk is cited.
            var cited = structure.Sections.Where(s => !s.IsOverlapOnly).Select(s => s.HeadingBlockIndex ?? -1).ToHashSet();
            foreach (NormalizedBlock block in content.Blocks.Where(b => b.EndOffset > structure.ContentStartOffset && b.StartOffset < chunk.EndOffset))
            {
                Assert.Contains(block.SectionBlockIndex ?? -1, cited);
            }

            // Overlap never crosses a section: the repeated text belongs to the section the chunk continues.
            if (structure.ContentStartOffset > chunk.StartOffset)
            {
                NormalizedBlock continued = content.Blocks.Last(b => b.StartOffset <= structure.ContentStartOffset);
                Assert.NotEqual(ContentBlockType.Heading, continued.Type);
                Assert.All(content.Blocks.Where(b => b.EndOffset > chunk.StartOffset && b.StartOffset < structure.ContentStartOffset),
                    b => Assert.Equal(continued.SectionBlockIndex, b.SectionBlockIndex));
                Assert.InRange(TokenEstimator.Estimate(content.Text.AsSpan(chunk.StartOffset, structure.ContentStartOffset - chunk.StartOffset)), 1, options.OverlapTokens);
            }

            foreach (ChunkTable table in structure.Tables)
            {
                NormalizedBlock? header = content.Blocks.FirstOrDefault(b => b.TableIndex == table.TableIndex && b.IsTableHeader);
                Assert.Equal(header?.Text, table.HeaderText);
                Assert.Equal(header is not null && header.StartOffset >= chunk.StartOffset && header.EndOffset <= chunk.EndOffset, table.HeaderInChunk);
            }
        }

        for (int i = 0; i < content.Text.Length; i++)
        {
            Assert.True(covered[i] || char.IsWhiteSpace(content.Text[i]), $"Character at {i} is not covered by any chunk.");
        }
    }
}

public sealed class PdfStructureRefinementTests
{
    [Fact]
    public void TitleIsTheRootAndNumberedSectionsUseOneLevelScale()
    {
        RawExtraction raw = Pipeline.Pdf(PasswordPolicyPdf());
        RawBlock title = Assert.Single(raw.Blocks, b => b.IsDocumentTitle);
        Assert.Equal(("Fictional Password Management Policy", 1), (title.Text, title.HeadingLevel!.Value));
        Assert.Equal(2, Assert.Single(raw.Blocks, b => b.Text == "1. Purpose").HeadingLevel);
        Assert.Equal(2, Assert.Single(raw.Blocks, b => b.Text == "5. Policy Review").HeadingLevel);
        Assert.Equal(3, Assert.Single(raw.Blocks, b => b.Text == "2.1 Multi-Factor Authentication").HeadingLevel);

        NormalizedContent content = ContentAssembler.Assemble(raw.Blocks, Pipeline.Limits);
        Assert.Equal(["Fictional Password Management Policy", "2. Password Requirements", "2.1 Multi-Factor Authentication"],
            Pipeline.Block(content, "2.1 Multi-Factor Authentication").HeadingPath);
        Assert.All(content.Blocks.Where(b => b.Type == ContentBlockType.Heading && b.BlockIndex != content.TitleBlockIndex),
            b => Assert.Equal("Fictional Password Management Policy", b.HeadingPath[0]));
    }

    [Fact]
    public void EndMarkerIsTextNotASection()
    {
        NormalizedContent content = ContentAssembler.Assemble(Pipeline.Pdf(PasswordPolicyPdf()).Blocks, Pipeline.Limits);
        NormalizedBlock end = Pipeline.Block(content, "End of Policy");
        Assert.Equal(ContentBlockType.Paragraph, end.Type);
        Assert.Equal("5. Policy Review", end.SectionHeading);
    }

    [Fact]
    public void MetadataLinesAreNotHeadingsAndKeepTheirLineBreaks()
    {
        NormalizedContent content = ContentAssembler.Assemble(Pipeline.Pdf(PasswordPolicyPdf()).Blocks, Pipeline.Limits);
        NormalizedBlock metadata = Assert.Single(content.Blocks, b => b.Text.StartsWith("Policy ID:", StringComparison.Ordinal));
        Assert.Equal(ContentBlockType.Paragraph, metadata.Type);
        Assert.Equal("Policy ID: FIC-SEC-002\nVersion: 2.0\nEffective date: 1 March 2026\nOwner: Fictional Information Security Office", metadata.Text);
        Assert.Equal(new DetectedDocumentMetadata("Fictional Password Management Policy", "FIC-SEC-002", "2.0"), content.Metadata);
    }

    [Fact]
    public void PageNumbersAndRepeatedRunningHeadersAreRemovedKeepingTheFirstOccurrence()
    {
        RawExtraction raw = Pipeline.Pdf(RemoteAccessStandardPdf());
        Assert.Equal(4, raw.PageCount);
        Assert.DoesNotContain(raw.Blocks, b => b.Text.StartsWith("Page ", StringComparison.Ordinal));
        RawBlock header = Assert.Single(raw.Blocks, b => b.Text == "Example Org - Remote Access Standard");
        Assert.Equal(1, header.PageNumber);
        Assert.Contains(raw.Warnings, w => w.Contains("Removed 4 page-number line(s) and 3 repeated page header/footer line(s)", StringComparison.Ordinal));
        // Body text is never treated as page furniture.
        Assert.Equal(36, raw.Blocks.Count(b => b.Text.StartsWith("Requirement R", StringComparison.Ordinal)));
    }

    [Fact]
    public void MarginTextOnASinglePageIsKept()
    {
        byte[] pdf = TestDocuments.Pdf(
            [TestDocuments.Body("Draft for review"), TestDocuments.Body("Visitors must sign in at reception.")],
            [TestDocuments.Body("Visitors must wear a badge.")]);
        RawExtraction raw = Pipeline.Pdf(pdf);
        Assert.Contains(raw.Blocks, b => b.Text.Contains("Draft for review", StringComparison.Ordinal));
        Assert.DoesNotContain(raw.Warnings, w => w.StartsWith("Removed", StringComparison.Ordinal));
    }

    [Fact]
    public void BoldRequirementsAndLabelLinesAreNotHeadings()
    {
        byte[] pdf = TestDocuments.Pdf([
            TestDocuments.H1("Fictional Clean Desk Policy"),
            TestDocuments.Body("This fictional policy keeps information on desks protected."),
            new PdfParagraph(11, true, "Screens must be locked whenever the desk is left"),
            TestDocuments.Body("The rule applies in every office and meeting room."),
            new PdfParagraph(11, true, "Owner: Facilities Team"),
            TestDocuments.Body("Questions go to the facilities desk."),
            new PdfParagraph(11, true, "Scope and Applicability"),
            TestDocuments.Body("All employees and visitors are covered.")]);
        RawExtraction raw = Pipeline.Pdf(pdf);
        Assert.Equal(ContentBlockType.Paragraph, Assert.Single(raw.Blocks, b => b.Text.StartsWith("Screens must", StringComparison.Ordinal)).Type);
        Assert.Equal(ContentBlockType.Paragraph, Assert.Single(raw.Blocks, b => b.Text == "Owner: Facilities Team").Type);
        Assert.Equal(ContentBlockType.Heading, Assert.Single(raw.Blocks, b => b.Text == "Scope and Applicability").Type); // a real bold label
    }

    [Fact]
    public void UnnumberedHeadingsTakeTheLevelOfNumberedHeadingsWithTheSameTypography()
    {
        RawExtraction raw = Pipeline.Pdf(FlowPdf(null, false,
            PTitle("Fictional Encryption Standard", 16),
            PSection("1. Purpose"), PText("This fictional standard defines encryption rules."),
            PSection("Definitions"), PText("Key: a secret value used by an algorithm."),
            PSub("1.1 Scope"), PText("It covers laptops and servers.")));
        Assert.Equal(1, Assert.Single(raw.Blocks, b => b.IsDocumentTitle).HeadingLevel);
        Assert.Equal(2, Assert.Single(raw.Blocks, b => b.Text == "1. Purpose").HeadingLevel);
        Assert.Equal(2, Assert.Single(raw.Blocks, b => b.Text == "Definitions").HeadingLevel);
        Assert.Equal(3, Assert.Single(raw.Blocks, b => b.Text == "1.1 Scope").HeadingLevel);
    }

    [Fact]
    public void NoTitleIsAssumedWhenNoHeadingStandsOut()
    {
        RawExtraction raw = Pipeline.Pdf(TestDocuments.Pdf([
            TestDocuments.H2("Scope"), TestDocuments.Body("All staff are covered by these fictional rules."),
            TestDocuments.H2("Rules"), TestDocuments.Body("Doors must be closed after use.")]));
        Assert.DoesNotContain(raw.Blocks, b => b.IsDocumentTitle);
        Assert.All(raw.Blocks.Where(b => b.Type == ContentBlockType.Heading), b => Assert.Equal(1, b.HeadingLevel));
    }

    [UnicodeFontFact]
    public void RightToLeftPdfTextIsRestoredToReadingOrder()
    {
        RawExtraction raw = Pipeline.Pdf(ArabicPolicyPdf());
        NormalizedContent content = ContentAssembler.Assemble(raw.Blocks, Pipeline.Limits);
        string flattened = content.Text.Replace('\n', ' ');
        foreach (var (_, logical) in ArabicPdfLines)
        {
            Assert.Contains(logical, flattened, StringComparison.Ordinal);
        }

        Assert.Equal("سياسة كلمات المرور التجريبية", content.Metadata.Title);
        Assert.Equal(["سياسة كلمات المرور التجريبية", "المتطلبات"], Pipeline.Block(content, "المتطلبات").HeadingPath);
        Assert.Contains(raw.Warnings, w => w.Contains("Right-to-left", StringComparison.Ordinal));

        var chunks = DocumentChunker.Chunk(content, Pipeline.Defaults);
        Pipeline.AssertInvariants(content, chunks, Pipeline.Defaults);
        Assert.Equal(["Page 1, Section “الغرض”", "Page 1, Section “المتطلبات”"], chunks.Select(Pipeline.Reference));
    }

    [UnicodeFontFact]
    public void ArabicWordsInsideALeftToRightLineKeepTheirOrder()
    {
        // Logical "Approved by مكتب الأمن today": the Arabic run is drawn right to left inside a left-to-right line.
        string visualRun = ArabicShaping.ToVisual("مكتب الأمن");
        RawExtraction raw = Pipeline.Pdf(TestDocuments.UnicodePdf($"Approved by {visualRun} today"));
        Assert.Equal("Approved by مكتب الأمن today", TextNormalizer.Normalize(Assert.Single(raw.Blocks).Text));
    }

    [UnicodeFontFact]
    public void LatinOnlyPdfsAreUnchangedByRightToLeftHandling()
    {
        RawExtraction raw = Pipeline.Pdf(TestDocuments.UnicodePdf("Café résumé naïve – Übersicht €15"));
        Assert.Equal("Café résumé naïve – Übersicht €15", Assert.Single(raw.Blocks).Text);
        Assert.DoesNotContain(raw.Warnings, w => w.Contains("Right-to-left", StringComparison.Ordinal));
    }
}

public sealed class DocxStructureRefinementTests
{
    [Fact]
    public void TitleStyleIsTheRootAndHeadingsAreLevelledBelowIt()
    {
        RawExtraction raw = Pipeline.Docx(AccessControlPolicyDocx());
        RawBlock title = Assert.Single(raw.Blocks, b => b.IsDocumentTitle);
        Assert.Equal(("Fictional Employee Access Control Policy", 1), (title.Text, title.HeadingLevel!.Value));
        Assert.All(raw.Blocks.Where(b => b.Type == ContentBlockType.Heading && !b.IsDocumentTitle), b => Assert.Equal(2, b.HeadingLevel));

        NormalizedContent content = ContentAssembler.Assemble(raw.Blocks, Pipeline.Limits);
        Assert.Equal(["Fictional Employee Access Control Policy", "Policy Review"], Pipeline.Block(content, "Policy Review").HeadingPath);
        Assert.Equal(new DetectedDocumentMetadata("Fictional Employee Access Control Policy", "FIC-SEC-005", "1.0"), content.Metadata);
    }

    [Fact]
    public void TableHeaderRowsAreFlagged()
    {
        RawBlock[] rows = Pipeline.Docx(AccessControlPolicyDocx()).Blocks.Where(b => b.Type == ContentBlockType.TableRow).ToArray();
        Assert.Equal([true, false, false, false], rows.Select(r => r.IsTableHeader));
        Assert.Equal("Role | Access level | Approval", rows[0].Text);

        // Without Word's header flag the first row counts only when it reads like column labels.
        RawBlock[] metadataTable = [.. Pipeline.Docx(TestDocuments.Docx(TestDocuments.DTable(["Policy ID", "FIC-1"], ["Owner", "IT"]))).Blocks];
        Assert.All(metadataTable, r => Assert.False(r.IsTableHeader));
        RawBlock[] labelled = [.. Pipeline.Docx(TestDocuments.Docx(TestDocuments.DTable(["Role", "Access"], ["Employee", "Standard"]))).Blocks];
        Assert.Equal([true, false], labelled.Select(r => r.IsTableHeader));
    }

    [Fact]
    public void AutomaticNumberingLabelsAreReconstructed()
    {
        RawExtraction raw = Pipeline.Docx(DataClassificationPolicyDocx());
        string[] texts = raw.Blocks.Where(b => b.Type is ContentBlockType.Heading or ContentBlockType.ListItem).Select(b => b.Text).ToArray();
        Assert.Equal(
        [
            "Fictional Data Classification Policy",
            "1. Purpose",
            "2. Classification Levels",
            "a) Public: information approved for release.",
            "b) Internal: information for employees only.",
            "c) Confidential: information limited to named groups.",
            "2.1 Handling Confidential Information",
            "a) encrypted at rest and in transit;",
            "b) shared only through approved channels;",
            "c) labelled on every page.",
            "2.2 Labelling",
            "(i) Documents carry the label in the header.",
            "(ii) Emails carry the label in the subject line.",
            "3. Data Retention Schedule",
            "4. Exceptions",
            "1. Submit the exception request form.",
            "2. Record the approval in the exceptions register."
        ], texts);
        Assert.Contains(raw.Warnings, w => w.StartsWith("16 automatic numbering label(s)", StringComparison.Ordinal));
        Assert.Equal(3, Assert.Single(raw.Blocks, b => b.Text == "2.1 Handling Confidential Information").HeadingLevel);
    }

    [Fact]
    public void FootnotesFollowTheParagraphThatReferencesThem()
    {
        List<RawBlock> blocks = [.. Pipeline.Docx(DataClassificationPolicyDocx()).Blocks];
        int reference = blocks.FindIndex(b => b.Text == "Exceptions are approved by the Data Protection Officer.[1]");
        Assert.True(reference >= 0);
        RawBlock note = blocks[reference + 1];
        Assert.Equal((ContentBlockType.Paragraph, "Footnote 1: The Data Protection Officer may delegate approval to a named deputy in writing."), (note.Type, note.Text));
        Assert.Null(note.ParagraphIndex); // a footnote is not a body paragraph
    }

    [Fact]
    public void ArabicWordDocumentsKeepLogicalOrderAndArabicSentenceBoundaries()
    {
        var (content, chunks) = Pipeline.Fixture("arabic-docx");
        Assert.Equal(new DetectedDocumentMetadata("سياسة أمن المعلومات التجريبية", "FIC-AR-001", null), content.Metadata);
        NormalizedBlock passwords = Assert.Single(content.Blocks, b => b.Text.StartsWith("يجب أن تتكون كلمة المرور", StringComparison.Ordinal));
        Assert.Contains("(MFA)", passwords.Text, StringComparison.Ordinal);
        Assert.Equal(["Front matter, Paragraphs 1–2", "Section “1. الغرض”, Paragraphs 3–4", "Section “2. كلمات المرور”, Paragraphs 5–7", "Section “3. الاستثناءات”, Paragraphs 8–9"],
            chunks.Select(Pipeline.Reference));
    }
}

public sealed class WordNumberingTests
{
    private static Level Lvl(int index, NumberFormatValues format, string text, int start = 1, bool legal = false)
    {
        var level = new Level(new StartNumberingValue { Val = start }, new NumberingFormat { Val = format }, new LevelText { Val = text }) { LevelIndex = index };
        if (legal)
        {
            level.Append(new IsLegalNumberingStyle());
        }

        return level;
    }

    [Fact]
    public void FormatsLettersRomanNumeralsStartValuesAndLegalNumbering()
    {
        var numbering = new WordNumbering(new DocumentFormat.OpenXml.Wordprocessing.Numbering(
            new AbstractNum(Lvl(0, NumberFormatValues.LowerLetter, "%1)")) { AbstractNumberId = 1 },
            new AbstractNum(Lvl(0, NumberFormatValues.UpperRoman, "%1."), Lvl(1, NumberFormatValues.Decimal, "%1.%2", legal: true)) { AbstractNumberId = 2 },
            new AbstractNum(Lvl(0, NumberFormatValues.Decimal, "Article %1", start: 5)) { AbstractNumberId = 3 },
            new AbstractNum(Lvl(0, NumberFormatValues.Ordinal, "%1")) { AbstractNumberId = 4 },
            new NumberingInstance(new AbstractNumId { Val = 1 }) { NumberID = 1 },
            new NumberingInstance(new AbstractNumId { Val = 2 }) { NumberID = 2 },
            new NumberingInstance(new AbstractNumId { Val = 3 }) { NumberID = 3 },
            new NumberingInstance(new AbstractNumId { Val = 1 }) { NumberID = 4 },
            new NumberingInstance(new AbstractNumId { Val = 4 }) { NumberID = 5 }));

        string?[] letters = Enumerable.Range(0, 27).Select(_ => numbering.Next(1, 0)).ToArray();
        Assert.Equal(("a)", "z)", "aa)"), (letters[0], letters[25], letters[26]));
        Assert.Equal("bb)", numbering.Next(4, 0)); // Word repeats the letter (aa, bb); another instance of the same list continues it
        for (int i = 0; i < 3; i++)
        {
            numbering.Next(2, 0);
        }

        // Legal numbering (isLgl) shows every level as an Arabic numeral, as Word does: "IV." then "4.1".
        Assert.Equal(("IV.", "4.1", "4.2"), (numbering.Next(2, 0), numbering.Next(2, 1), numbering.Next(2, 1)));
        Assert.Equal("Article 5", numbering.Next(3, 0));
        Assert.Null(numbering.Next(5, 0)); // unsupported format: no label rather than a wrong one
        Assert.True(numbering.UnsupportedFormat);
        Assert.Null(numbering.Next(0, 0)); // numId 0 switches numbering off
    }
}

public sealed class AssemblerRefinementTests
{
    [Fact]
    public void DeclaredMetadataIsReadOnlyFromFrontMatter()
    {
        NormalizedContent content = ContentAssembler.Assemble(
        [
            new RawBlock(ContentBlockType.Heading, "Fictional Backup Policy", HeadingLevel: 1, IsDocumentTitle: true),
            new RawBlock(ContentBlockType.TableRow, "Document number | DOC-0042", TableIndex: 1, RowIndex: 1),
            new RawBlock(ContentBlockType.Heading, "1. Scope", HeadingLevel: 2),
            new RawBlock(ContentBlockType.Paragraph, "Version: 9.9"),
            new RawBlock(ContentBlockType.Paragraph, "Backups run nightly.")
        ], Pipeline.Limits);
        Assert.Equal(new DetectedDocumentMetadata("Fictional Backup Policy", "DOC-0042", null), content.Metadata);
    }

    [Fact]
    public void IdentifiersNeedADigitAndALabel()
    {
        Assert.Null(StructureRules.DeclaredIdentifier("Policy: Password Management"));
        Assert.Null(StructureRules.DeclaredIdentifier("Reference: Handbook"));
        Assert.Equal("POL-7", StructureRules.DeclaredIdentifier("Policy No.: POL-7"));
        Assert.Equal("2.1", StructureRules.DeclaredVersion("Document version 2.1"));
        Assert.Null(StructureRules.DeclaredVersion("This version applies to staff."));
    }

    [Fact]
    public void EndMarkersAreNeverSectionHeadings()
    {
        NormalizedContent content = ContentAssembler.Assemble(
        [
            new RawBlock(ContentBlockType.Heading, "1 Rules", HeadingLevel: 1),
            new RawBlock(ContentBlockType.Paragraph, "Lock the door."),
            new RawBlock(ContentBlockType.Heading, "— End of Document —", HeadingLevel: 1)
        ], Pipeline.Limits);
        Assert.Equal((ContentBlockType.Paragraph, "1 Rules"), (content.Blocks[2].Type, content.Blocks[2].SectionHeading));
        Assert.True(StructureRules.IsEndMarker("*** END ***"));
        Assert.True(StructureRules.IsEndMarker("نهاية السياسة"));
        Assert.False(StructureRules.IsEndMarker("End-user devices"));
    }

    [Fact]
    public void NothingOutranksTheTitleAndASingleTopHeadingIsTheTitle()
    {
        NormalizedContent flagged = ContentAssembler.Assemble(
        [
            new RawBlock(ContentBlockType.Heading, "Fictional Policy", HeadingLevel: 1, IsDocumentTitle: true),
            new RawBlock(ContentBlockType.Heading, "Purpose", HeadingLevel: 1),
            new RawBlock(ContentBlockType.Paragraph, "Text.")
        ], Pipeline.Limits);
        Assert.Equal((2, 0), (flagged.Blocks[1].HeadingLevel!.Value, flagged.TitleBlockIndex!.Value));
        Assert.Equal(["Fictional Policy", "Purpose"], flagged.Blocks[2].HeadingPath);

        NormalizedContent derived = ContentAssembler.Assemble(
        [
            new RawBlock(ContentBlockType.Heading, "Fictional Policy", HeadingLevel: 1),
            new RawBlock(ContentBlockType.Heading, "Purpose", HeadingLevel: 2),
            new RawBlock(ContentBlockType.Heading, "Scope", HeadingLevel: 2)
        ], Pipeline.Limits);
        Assert.Equal(0, derived.TitleBlockIndex);

        NormalizedContent flat = ContentAssembler.Assemble(
        [
            new RawBlock(ContentBlockType.Heading, "Purpose", HeadingLevel: 1),
            new RawBlock(ContentBlockType.Heading, "Scope", HeadingLevel: 1)
        ], Pipeline.Limits);
        Assert.Null(flat.TitleBlockIndex);
    }
}

public sealed class ChunkingRefinementTests
{
    private static readonly ChunkingOptions Small = new(100, 160, 20, 12);

    private static string Sentence(int i) => $"Rule {i}: employees must lock their screens and report suspected incidents within 24 hours.";

    [Theory]
    [InlineData("password-pdf")]
    [InlineData("remote-access-pdf")]
    [InlineData("access-control-docx")]
    [InlineData("data-classification-docx")]
    [InlineData("arabic-docx")]
    public void FixturesSatisfyEveryChunkingGuarantee(string fixture)
    {
        var (content, chunks) = Pipeline.Fixture(fixture);
        Pipeline.AssertInvariants(content, chunks, Pipeline.Defaults);
        IReadOnlyList<ChunkDraft> again = Pipeline.Fixture(fixture).Chunks;
        Assert.Equal(chunks.Select(c => (c.StartOffset, c.EndOffset, c.ContentHash)), again.Select(c => (c.StartOffset, c.EndOffset, c.ContentHash)));
    }

    [Theory]
    [InlineData(200, 320, 60, 12)]
    [InlineData(120, 200, 40, 30)]
    [InlineData(1000, 1600, 0, 0)]
    public void GuaranteesHoldForOtherConfigurations(int target, int maximum, int overlap, int minimum)
    {
        var options = new ChunkingOptions(target, maximum, overlap, minimum);
        foreach (string fixture in new[] { "password-pdf", "remote-access-pdf", "data-classification-docx" })
        {
            NormalizedContent content = Pipeline.Fixture(fixture).Content;
            Pipeline.AssertInvariants(content, DocumentChunker.Chunk(content, options), options);
        }
    }

    [Fact]
    public void UnrelatedShortSectionsAreNotCombined()
    {
        // The owner's DOCX observation: "Access Permissions", "Account Termination" and "Policy Review" shared one
        // chunk labelled only "Access Permissions". Each is now its own unit with its own citation.
        var (content, chunks) = Pipeline.Fixture("access-control-docx");
        Assert.Equal(
        [
            "Front matter, Paragraphs 1–4",
            "Section “Purpose”, Paragraphs 5–6",
            "Section “Scope”, Paragraphs 7–8",
            "Section “Access Permissions”, Paragraphs 9–13, Table 1, Rows 1–4",
            "Section “Account Termination”, Paragraphs 14–15",
            "Section “Policy Review”, Paragraphs 16–17"
        ], chunks.Select(Pipeline.Reference));
        Assert.NotEqual(Pipeline.ChunkOf(chunks, Pipeline.Block(content, "Account Termination")).ChunkIndex,
            Pipeline.ChunkOf(chunks, Pipeline.Block(content, "Policy Review")).ChunkIndex);
    }

    [Fact]
    public void PdfSectionsAreCitedPreciselyAndRelatedSubsectionsStayWithTheirParent()
    {
        // The owner's PDF observation: one chunk held the title, metadata, Purpose and Password Requirements but was
        // cited only as the title.
        var (_, chunks) = Pipeline.Fixture("password-pdf");
        Assert.Equal(
        [
            "Page 1, Front matter",
            "Page 1, Section “1. Purpose”",
            "Page 1, Sections “2. Password Requirements”, “2.1 Multi-Factor Authentication”",
            "Page 2, Section “3. Password Rotation”",
            "Page 2, Section “4. Account Lockout”",
            "Page 2, Section “5. Policy Review”"
        ], chunks.Select(Pipeline.Reference));
        ChunkDraft requirements = chunks[2];
        Assert.Equal("2.1 Multi-Factor Authentication", requirements.SectionHeading); // primary: the section with the most text
        Assert.Contains("Exception: break-glass accounts", requirements.Text, StringComparison.Ordinal); // exception kept with its rule
        Assert.Contains("Policy ID: FIC-SEC-002", chunks[0].Text, StringComparison.Ordinal);
        Assert.Contains("End of Policy", chunks[^1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public void RelatedSubsectionsOfOneSectionAreMergedWhenTheyFit()
    {
        var (content, chunks) = Pipeline.Fixture("data-classification-docx");
        ChunkDraft levels = Pipeline.ChunkOf(chunks, Pipeline.Block(content, "2. Classification Levels"));
        Assert.Equal(levels.ChunkIndex, Pipeline.ChunkOf(chunks, Pipeline.Block(content, "2.1 Handling Confidential Information")).ChunkIndex);
        Assert.Equal(levels.ChunkIndex, Pipeline.ChunkOf(chunks, Pipeline.Block(content, "2.2 Labelling")).ChunkIndex);
        Assert.Equal(["2. Classification Levels", "2.1 Handling Confidential Information", "2.2 Labelling"], levels.Structure.Sections.Select(s => s.Heading));
        Assert.NotEqual(levels.ChunkIndex, Pipeline.ChunkOf(chunks, Pipeline.Block(content, "3. Data Retention Schedule")).ChunkIndex);
    }

    [Fact]
    public void LongSectionsSplitWithOverlapOnlyInsideTheSection()
    {
        var (content, chunks) = Pipeline.Fixture("remote-access-pdf");
        NormalizedBlock heading = Pipeline.Block(content, "2. Remote Access Requirements");
        List<ChunkDraft> section = chunks.Where(c => c.Structure.Sections.Any(s => s.HeadingBlockIndex == heading.BlockIndex && !s.IsOverlapOnly)).ToList();
        Assert.True(section.Count >= 4, "A section of about 2,000 estimated tokens needs several chunks.");
        Assert.Equal(section[0].StartOffset, section[0].Structure.ContentStartOffset); // a section starts without overlap
        Assert.All(section.Skip(1), c =>
        {
            Assert.True(c.Structure.ContentStartOffset > c.StartOffset, "Continuation chunks repeat the end of the previous chunk.");
            Assert.StartsWith("Requirement R", c.Text, StringComparison.Ordinal); // whole requirements, never a fragment
        });
        Assert.All(chunks, c => Assert.True(c.EstimatedTokenCount <= 800));

        ChunkDraft exceptions = Pipeline.ChunkOf(chunks, Pipeline.Block(content, "3. Exceptions"));
        Assert.Equal(exceptions.StartOffset, exceptions.Structure.ContentStartOffset);
        Assert.Equal(Pipeline.ChunkOf(chunks, Pipeline.Block(content, "The following requirements apply to every remote session:")).ChunkIndex,
            Pipeline.ChunkOf(chunks, content.Blocks.First(b => b.Text.StartsWith("Requirement R01", StringComparison.Ordinal))).ChunkIndex);
    }

    [Fact]
    public void LargeTablesCarryTheirColumnHeadersIntoEveryChunk()
    {
        var (_, chunks) = Pipeline.Fixture("data-classification-docx");
        List<ChunkDraft> withTable = chunks.Where(c => c.Structure.Tables.Count > 0).ToList();
        Assert.True(withTable.Count >= 2);
        Assert.True(withTable[0].Structure.Tables[0].HeaderInChunk);
        Assert.All(withTable, c =>
        {
            ChunkTable table = Assert.Single(c.Structure.Tables);
            Assert.Equal(("Record type | Classification | Retention period | Disposal method", 1), (table.HeaderText, table.HeaderRowIndex!.Value));
        });
        ChunkDraft later = withTable[^1];
        Assert.False(later.Structure.Tables[0].HeaderInChunk);
        string header = EmbeddingInput.Header(new EmbeddingContext("Data Classification", null, 1, null, null), later.HeadingPath, later.Structure);
        Assert.Contains("Table 1 columns: Record type | Classification | Retention period | Disposal method", header, StringComparison.Ordinal);
        Assert.DoesNotContain("Record type | Classification", later.Text, StringComparison.Ordinal); // the source text is not altered
    }

    [Fact]
    public void SmallTablesStayInOneChunk()
    {
        var (content, chunks) = Pipeline.Run(Small,
            new RawBlock(ContentBlockType.Heading, "1 Access", HeadingLevel: 1),
            new RawBlock(ContentBlockType.Paragraph, Sentence(1) + " " + Sentence(2)),
            new RawBlock(ContentBlockType.TableRow, "Role | Access level | Approval", TableIndex: 1, RowIndex: 1, IsTableHeader: true),
            new RawBlock(ContentBlockType.TableRow, "Employee | Standard access | Line manager", TableIndex: 1, RowIndex: 2),
            new RawBlock(ContentBlockType.TableRow, "Contractor | Limited access | Line manager and IT", TableIndex: 1, RowIndex: 3),
            new RawBlock(ContentBlockType.TableRow, "Administrator | Privileged access | Security Office", TableIndex: 1, RowIndex: 4));
        Assert.True(chunks.Count >= 2);
        ChunkTable table = Assert.Single(Assert.Single(chunks, c => c.Structure.Tables.Count > 0).Structure.Tables);
        Assert.Equal((1, 4, true), (table.FirstRowIndex, table.LastRowIndex, table.HeaderInChunk));
        Pipeline.AssertInvariants(content, chunks, Small);
    }

    [Fact]
    public void AnIntroductionStaysWithTheListItIntroduces()
    {
        var (content, chunks) = Pipeline.Run(Small,
            new RawBlock(ContentBlockType.Heading, "1 Devices", HeadingLevel: 1),
            new RawBlock(ContentBlockType.Paragraph, string.Join(' ', Enumerable.Range(1, 3).Select(Sentence))),
            new RawBlock(ContentBlockType.Paragraph, "The following rules apply:"),
            new RawBlock(ContentBlockType.ListItem, "Laptops are encrypted before they are issued to staff."),
            new RawBlock(ContentBlockType.ListItem, "Phones are enrolled in device management before use."),
            new RawBlock(ContentBlockType.ListItem, "Lost devices are reported to the service desk at once."));
        Assert.True(chunks.Count >= 2);
        Assert.Equal(Pipeline.ChunkOf(chunks, Pipeline.Block(content, "The following rules apply:")).ChunkIndex,
            Pipeline.ChunkOf(chunks, Pipeline.Block(content, "Laptops are encrypted before they are issued to staff.")).ChunkIndex);
        Pipeline.AssertInvariants(content, chunks, Small);
    }

    [Fact]
    public void QualifyingSentencesAreNotSeparatedFromTheirRequirement()
    {
        RawBlock[] blocks = [new RawBlock(ContentBlockType.Heading, "1 Screens", HeadingLevel: 1),
            .. Enumerable.Range(1, 12).SelectMany(i => new[]
            {
                new RawBlock(ContentBlockType.Paragraph, $"Rule {i}: staff must lock their screen before leaving the desk for any reason at all."),
                new RawBlock(ContentBlockType.Paragraph, $"However, rule {i} does not apply inside the secured operations room.")
            })];
        var (content, chunks) = Pipeline.Run(Small, blocks);
        Assert.True(chunks.Count > 3);
        Assert.All(chunks, c => Assert.False(content.Text[c.Structure.ContentStartOffset..].StartsWith("However", StringComparison.Ordinal),
            $"Chunk {c.ChunkIndex} starts with a qualifier separated from its rule."));
        Pipeline.AssertInvariants(content, chunks, Small);
    }

    [Fact]
    public void ATinyFinalSectionJoinsThePreviousChunkAndIsCited()
    {
        var (content, chunks) = Pipeline.Run(Pipeline.Defaults,
            new RawBlock(ContentBlockType.Heading, "1 Access", HeadingLevel: 1),
            new RawBlock(ContentBlockType.Paragraph, Sentence(1) + " " + Sentence(2)),
            new RawBlock(ContentBlockType.Heading, "2 Review", HeadingLevel: 1),
            new RawBlock(ContentBlockType.Paragraph, "Reviewed yearly."));
        ChunkDraft chunk = Assert.Single(chunks);
        Assert.Equal("Sections “1 Access”, “2 Review”", Pipeline.Reference(chunk));
        Pipeline.AssertInvariants(content, chunks, Pipeline.Defaults);
    }

    [Fact]
    public void AMinimumAboveHalfTheTargetIsRejected()
    {
        NormalizedContent content = ContentAssembler.Assemble([new RawBlock(ContentBlockType.Paragraph, "Text.")], Pipeline.Limits);
        Assert.Throws<ArgumentException>(() => DocumentChunker.Chunk(content, new ChunkingOptions(100, 160, 20, 60)));
        Assert.Throws<ArgumentException>(() => DocumentChunker.Chunk(content, new ChunkingOptions(100, 160, 20, -1)));
    }
}

public sealed class CitationAndEmbeddingTests
{
    private static ChunkSection Section(string[] path, int heading, int first, int last, int start, int end, bool frontMatter = false, bool overlapOnly = false) =>
        new(path, path.Length, heading, last + 1, 10, first, last, start, end, null, null, first + 1, last + 1, 10, frontMatter, overlapOnly);

    [Fact]
    public void ChunkReferencesNameEverySectionWithNewText()
    {
        var structure = new ChunkStructure(0, 1,
        [
            Section(["Policy", "1 Old"], 0, 0, 1, 0, 40, overlapOnly: true),
            Section(["Policy", "2 A"], 2, 2, 3, 42, 80),
            Section(["Policy", "3 B"], 4, 4, 5, 82, 120),
            Section(["Policy", "4 C"], 6, 6, 7, 122, 160),
            Section(["Policy", "5 D"], 8, 8, 9, 162, 200)
        ], [new ChunkTable(2, 3, 7, 1, "Role | Access", false)]);
        Assert.Equal("Sections “2 A”, “3 B”, “4 C” and 1 more, Paragraphs 1–10, Table 2, Rows 3–7",
            CitationFormatter.SourceReference(null, null, "2 A", 1, 10, structure));
        Assert.Equal("Section “3 B”, Paragraphs 5–6", CitationFormatter.SectionReference(structure.Sections[2]));
    }

    [Fact]
    public void HeadingOnlySpansAndFrontMatterAreLabelledHonestly()
    {
        var structure = new ChunkStructure(0, 1,
        [
            Section(["Fictional Policy"], 0, 0, 0, 0, 16, frontMatter: true), // the bare title
            Section(["Fictional Policy", "1 Purpose"], 1, 1, 2, 18, 60)
        ], []);
        Assert.Equal("Page 3, Section “1 Purpose”", CitationFormatter.SourceReference(3, 3, "1 Purpose", null, null, structure));

        var frontMatter = new ChunkStructure(0, 0, [Section(["Fictional Policy"], 0, 0, 2, 0, 90, frontMatter: true)], []);
        Assert.Equal("Front matter, Paragraphs 1–3", CitationFormatter.SourceReference(null, null, "Fictional Policy", 1, 3, frontMatter));
        Assert.Equal("Front matter, Paragraphs 1–3", CitationFormatter.SectionReference(frontMatter.Sections[0]));
    }

    [Fact]
    public void PipelineOneChunksWithoutStructureKeepTheirReference() =>
        Assert.Equal("Page 4, Section “3.2 Password Rotation”", CitationFormatter.SourceReference(4, 4, "3.2 Password Rotation", null, null, null));

    [Fact]
    public void EmbeddingInputAddsContextWithoutChangingTheSourceText()
    {
        var (content, chunks) = Pipeline.Fixture("password-pdf");
        ChunkDraft rotation = chunks.Single(c => c.SectionHeading == "3. Password Rotation");
        var context = new EmbeddingContext("Password Management Policy", "Information Security", 2, content.Metadata.DeclaredIdentifier, content.Metadata.DeclaredVersion);
        var chunk = new DocumentChunk(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1, rotation.ChunkIndex, rotation.Text, rotation.EstimatedTokenCount,
            rotation.SectionHeading, rotation.HeadingPath, rotation.StartPage, rotation.EndPage, rotation.FirstBlockIndex, rotation.LastBlockIndex,
            rotation.FirstParagraphIndex, rotation.LastParagraphIndex, rotation.StartOffset, rotation.EndOffset, rotation.ContentHash, "test", DateTimeOffset.UnixEpoch,
            rotation.Structure);

        string input = EmbeddingInput.Build(context, chunk, content.Metadata.Title);
        Assert.Equal(
            "Document: Password Management Policy\n" +
            "Document identifier: FIC-SEC-002\n" +
            "Category: Information Security\n" +
            "Version: 2 (the document states version 2.0)\n" +
            "Section: 3. Password Rotation\n\n" + rotation.Text, input);
        Assert.EndsWith(chunk.Text, input, StringComparison.Ordinal);
        Assert.Equal(EmbeddingInput.Hash(input), EmbeddingInput.Hash(EmbeddingInput.Build(context, chunk, content.Metadata.Title)));
        Assert.NotEqual(EmbeddingInput.Hash(input), EmbeddingInput.Hash(EmbeddingInput.Build(context with { CategoryName = "HR" }, chunk, content.Metadata.Title)));
    }

    [Fact]
    public void EmbeddingHeaderListsDistinctSectionsOnce()
    {
        var (_, chunks) = Pipeline.Fixture("data-classification-docx");
        ChunkDraft levels = chunks.Single(c => c.Structure.Sections.Any(s => s.Heading == "2.2 Labelling"));
        string header = EmbeddingInput.Header(new EmbeddingContext("Fictional Data Classification Policy", null, 1, null, null), levels.HeadingPath, levels.Structure);
        Assert.EndsWith("Sections: 2. Classification Levels > 2.1 Handling Confidential Information; 2. Classification Levels > 2.2 Labelling", header, StringComparison.Ordinal);
        Assert.Equal("Version: 1", header.Split('\n')[1]); // no declared version: only the system version
    }
}

public sealed class RefinementOptionsTests
{
    [Fact]
    public void PipelineVersionAndMinimumSizeAreValidated()
    {
        var validator = new DocumentProcessingOptionsValidator();
        Assert.Equal("spi-pipeline-3.0", new DocumentProcessingOptions().PipelineVersion);
        Assert.Equal(new ChunkingOptions(500, 800, 80, 12), new DocumentProcessingOptions().Chunking);
        Assert.False(validator.Validate(null, new DocumentProcessingOptions { ChunkMinimumTokens = 300 }).Succeeded);
        Assert.False(validator.Validate(null, new DocumentProcessingOptions { ChunkMinimumTokens = -1 }).Succeeded);
        Assert.True(validator.Validate(null, new DocumentProcessingOptions { ChunkMinimumTokens = 0 }).Succeeded);
    }
}
