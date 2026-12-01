using SecurityPolicy.Application.Processing;
using SecurityPolicy.Domain.Processing;
using SecurityPolicy.Infrastructure.Processing;
using SecurityPolicy.Tests.Shared;

namespace SecurityPolicy.UnitTests.Phase3;

/// <summary>
/// Enterprise-framework characteristics (pipeline 2.1), measured against generated ground truth: deep numbering,
/// control identifiers, annexes, cross-references, long clauses, qualifiers, tables of contents, running headers that
/// change per chapter, side-margin notices, two-column pages, multi-page PDF tables and Word requirement matrices.
/// </summary>
public sealed class EnterpriseDocumentTests
{
    private static (NormalizedContent Content, IReadOnlyList<ChunkDraft> Chunks, RawExtraction Raw) Process(GeneratedDocument document)
    {
        RawExtraction raw = document.ContentType == EnterpriseFixtures.PdfType ? Pipeline.Pdf(document.Content) : Pipeline.Docx(document.Content);
        var (content, chunks) = Pipeline.Run(raw);
        return (content, chunks, raw);
    }

    public static TheoryData<string> Documents => ["catalog", "isms", "two-column", "pdf-table", "docx-matrix"];

    private static GeneratedDocument Build(string name) => name switch
    {
        "catalog" => EnterpriseFixtures.ControlCatalog(3, 4),
        "isms" => EnterpriseFixtures.IsmsStandard(),
        "two-column" => EnterpriseFixtures.TwoColumnPdf(),
        "pdf-table" => EnterpriseFixtures.MultiPageTablePdf(),
        "docx-matrix" => EnterpriseFixtures.RequirementsMatrixDocx(),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    [Theory]
    [MemberData(nameof(Documents))]
    public void EverySentenceIsKeptOnceAndCitedWithItsOwnSection(string name)
    {
        GeneratedDocument document = Build(name);
        var (content, chunks, _) = Process(document);
        EvaluationResult result = CorpusEvaluator.Evaluate(content, chunks, Pipeline.Defaults, document.Truth);
        Assert.True(result.Missing.Count == 0, "Missing: " + string.Join(" | ", result.Missing.Take(3)));
        Assert.True(result.Miscited.Count == 0, "Miscited: " + string.Join(" | ", result.Miscited.Take(3)));
        Assert.Equal((0, 0, 0), (result.Duplicated, result.ChunkInvariantViolations, result.UncoveredCharacters));
        Pipeline.AssertInvariants(content, chunks, Pipeline.Defaults);
    }

    [Fact]
    public void ControlCatalogKeepsIdentifiersNumbersBulletsAndStableLevels()
    {
        var (content, _, raw) = Process(EnterpriseFixtures.ControlCatalog(3, 4));
        // Identifiers and section numbers drawn apart from their titles are joined to them.
        NormalizedBlock control = Pipeline.Block(content, "AC-2 LOG RETENTION 2");
        Assert.Equal(ContentBlockType.Heading, control.Type);
        Assert.Equal(ContentBlockType.Heading, Pipeline.Block(content, "1.2 CONTROL STRUCTURE").Type);
        // Every control heading has the same level throughout the document (no drift).
        int[] levels = [.. content.Blocks.Where(b => b.Type == ContentBlockType.Heading && System.Text.RegularExpressions.Regex.IsMatch(b.Text, "^[A-Z]{2}-\\d+ "))
            .Select(b => b.HeadingLevel!.Value).Distinct()];
        Assert.Single(levels);
        Assert.Equal(12, content.Blocks.Count(b => b.Type == ContentBlockType.Heading && System.Text.RegularExpressions.Regex.IsMatch(b.Text, "^[A-Z]{2}-\\d+ ")));
        Assert.Contains(content.Blocks, b => b.Type == ContentBlockType.ListItem && b.Text.StartsWith("• Evidence 1 for AC-1", StringComparison.Ordinal));
        // Running headers that change per chapter and the vertical side-margin notice are kept only once each.
        Assert.Equal(1, content.Blocks.Count(b => b.Text.Contains("Example Org fictional", StringComparison.Ordinal)));
        // The chapter-two header repeats on five pages and is kept once; the chapter-one header (two of seven pages) is
        // below the repetition threshold and is conservatively kept.
        Assert.Equal(1, content.Blocks.Count(b => b.Text == "FIC CATALOG 053 | CHAPTER TWO"));
        Assert.Equal(new DetectedDocumentMetadata("Fictional Security and Privacy Control Catalog", "FIC-CAT-053", "5.1"), content.Metadata);
        // Cross-references are kept verbatim; dot leaders are reduced and the contents entries are recognisable.
        Assert.Contains(content.Blocks, b => b.Text == "Related Controls: AC-3, AU-2, see section 1.2.");
        NormalizedBlock contents = Assert.Single(content.Blocks, b => b.Text.StartsWith("3.1 ACCESS CONTROL", StringComparison.Ordinal));
        Assert.DoesNotContain(".....", contents.Text, StringComparison.Ordinal);
        Assert.True(StructureRules.TableOfContentsShare(contents.Text) > 0.5);
        Assert.Contains(raw.Warnings, w => w.StartsWith("Removed", StringComparison.Ordinal));
    }

    [Fact]
    public void ManagementStandardKeepsClauseAndAnnexHierarchy()
    {
        var (content, chunks, _) = Process(EnterpriseFixtures.IsmsStandard());
        Assert.Equal(2, Pipeline.Block(content, "4 Context of the organization").HeadingLevel);
        Assert.Equal(4, Pipeline.Block(content, "6.1.2 Risk assessment").HeadingLevel);
        Assert.Equal(2, Pipeline.Block(content, "Annex A (normative) Reference controls").HeadingLevel);
        Assert.Equal(3, Pipeline.Block(content, "A.5 Theme 5 controls").HeadingLevel);
        NormalizedBlock annexControl = Pipeline.Block(content, "A.5.1 Control 5.1");
        Assert.Equal(4, annexControl.HeadingLevel);
        Assert.Equal(["Fictional Information Security Management Standard", "Annex A (normative) Reference controls", "A.5 Theme 5 controls", "A.5.1 Control 5.1"],
            annexControl.HeadingPath);
        Assert.Equal(new DetectedDocumentMetadata("Fictional Information Security Management Standard", "FIC-ISMS-27K", "3"), content.Metadata);

        // The long clause is split inside the clause with overlap, never into the next clause.
        NormalizedBlock clause = Pipeline.Block(content, "6.1.2 Risk assessment");
        List<ChunkDraft> parts = chunks.Where(c => c.Structure.Sections.Any(s => s.HeadingBlockIndex == clause.BlockIndex && !s.IsOverlapOnly)).ToList();
        Assert.True(parts.Count >= 2);
        Assert.All(parts.Skip(1), p => Assert.True(p.Structure.ContentStartOffset > p.StartOffset));
        ChunkDraft treatment = Pipeline.ChunkOf(chunks, Pipeline.Block(content, "6.1.3 Risk treatment"));
        Assert.Contains("However, controls can also come from other sources.", treatment.Text, StringComparison.Ordinal); // qualifier kept
    }

    [Fact]
    public void TwoColumnPagesAreReadColumnByColumn()
    {
        var (content, _, _) = Process(EnterpriseFixtures.TwoColumnPdf());
        int lastLeft = content.Text.IndexOf("Left column sentence 12", StringComparison.Ordinal);
        int firstRight = content.Text.IndexOf("Right column sentence 1 ", StringComparison.Ordinal);
        Assert.True(lastLeft >= 0 && firstRight > lastLeft, "The whole left column precedes the right column.");
        Assert.Equal(ContentBlockType.Heading, Pipeline.Block(content, "Left column").Type);
        Assert.Equal(ContentBlockType.Heading, Pipeline.Block(content, "Right column").Type);
    }

    [Fact]
    public void PdfTablesAreRebuiltAsRowsAcrossPages()
    {
        var (content, chunks, _) = Process(EnterpriseFixtures.MultiPageTablePdf(90));
        List<NormalizedBlock> rows = content.Blocks.Where(b => b.Type == ContentBlockType.TableRow).ToList();
        Assert.Equal(90, rows.Count(r => !r.IsTableHeader));
        Assert.Single(rows.Select(r => r.TableIndex).Distinct()); // one table continued over the pages
        Assert.Equal("Record class R027 | 1 years | Owner team 6", Assert.Single(rows, r => r.Text.StartsWith("Record class R027", StringComparison.Ordinal)).Text);
        Assert.All(rows.Where(r => r.IsTableHeader), r => Assert.Equal("Record | Retention | Owner", r.Text));
        Assert.All(chunks.SelectMany(c => c.Structure.Tables), t => Assert.Equal("Record | Retention | Owner", t.HeaderText));
        Assert.DoesNotContain(content.Blocks, b => b.Type == ContentBlockType.Heading && b.Text is "Record" or "Retention" or "Owner");
    }

    [Fact]
    public void WordRequirementMatrixKeepsNumberingQualifiersAndTableContext()
    {
        var (content, chunks, _) = Process(EnterpriseFixtures.RequirementsMatrixDocx());
        Assert.Equal(new DetectedDocumentMetadata("Fictional Payment Data Security Requirements", "FIC-PAY-4", "4.0"), content.Metadata);
        NormalizedBlock requirement = Assert.Single(content.Blocks, b => b.Text.StartsWith("Requirement 3.4 mandates", StringComparison.Ordinal));
        Assert.Contains("Applicability notes: requirement 3.4 does not apply", requirement.Text, StringComparison.Ordinal);
        Assert.Equal("3.4 Sub-requirement 3.4 controls", requirement.SectionHeading);
        List<ChunkDraft> tableChunks = chunks.Where(c => c.Structure.Tables.Count > 0).ToList();
        Assert.True(tableChunks.Count >= 2);
        Assert.All(tableChunks, c => Assert.Equal("Requirement | Testing procedure | Expected evidence", c.Structure.Tables[0].HeaderText));
    }

    [Fact]
    public void DotLeadersAreNormalizedButEllipsesAreNot()
    {
        Assert.Equal("1.2 Scope … 7", TextNormalizer.Normalize("1.2 Scope ............... 7"));
        Assert.Equal("Annex A … 12", TextNormalizer.Normalize("Annex A . . . . . . . 12"));
        Assert.Equal("Wait... then four.... dots", TextNormalizer.Normalize("Wait... then four.... dots"));
        Assert.True(StructureRules.IsTableOfContentsEntry("1.2 Scope … 7"));
        Assert.True(StructureRules.IsTableOfContentsEntry("Preface … iv"));
        Assert.False(StructureRules.IsTableOfContentsEntry("Passwords must be changed every 90 days."));
    }

    [Fact]
    public void DetachedMarkersAreOnlyJoinedOnTheSameLine()
    {
        // "1.2" and its heading on one line are joined; a number alone on its own line (e.g. a footnote number) is not.
        byte[] pdf = EnterpriseFixtures.LayoutPdf(
        [
            new EnterpriseFixtures.Row([new EnterpriseFixtures.Run(72, "Fictional Numbering Test", 16, true)], 10),
            new EnterpriseFixtures.Row([new EnterpriseFixtures.Run(72, "1.2", 12, true), new EnterpriseFixtures.Run(110, "TARGET AUDIENCE", 12, true)], 8),
            new EnterpriseFixtures.Row([new EnterpriseFixtures.Run(72, "This fictional text is for all staff members of Example Org.")], 8),
            new EnterpriseFixtures.Row([new EnterpriseFixtures.Run(72, "14")], 8),
            new EnterpriseFixtures.Row([new EnterpriseFixtures.Run(72, "A further paragraph follows the number above.")], 8)
        ], sideNotice: null);
        RawExtraction raw = Pipeline.Pdf(pdf);
        Assert.Contains(raw.Blocks, b => b.Type == ContentBlockType.Heading && b.Text == "1.2 TARGET AUDIENCE");
        Assert.Contains(raw.Blocks, b => b.Text.Contains("14", StringComparison.Ordinal) && !b.Text.Contains("TARGET", StringComparison.Ordinal));
    }
}
