using SecurityPolicy.Application.Processing;
using SecurityPolicy.Domain.Processing;
using SecurityPolicy.Tests.Shared;

namespace SecurityPolicy.UnitTests.Phase3;

/// <summary>
/// Regression tests for the two issues the owner found in manual testing of pipeline 2.0 (fixed in 2.1): an end
/// marker carrying the policy identifier became a section heading, and two metadata fields on one line
/// ("Policy ID: POL-SEC-001 Version: 1.0") were not detected.
/// </summary>
public sealed class ObservedIssuesTests
{
    private static (NormalizedContent Content, IReadOnlyList<ChunkDraft> Chunks) Observed() => Pipeline.Run(Pipeline.Pdf(PolicyFixtures.ObservedPasswordPolicyPdf()));

    [Fact]
    public void EndMarkerWithIdentifierIsPreservedTextNotASection()
    {
        var (content, chunks) = Observed();
        NormalizedBlock marker = Pipeline.Block(content, "End of Policy — POL-SEC-001"); // exact text preserved
        Assert.Equal(ContentBlockType.Paragraph, marker.Type);
        Assert.Null(marker.HeadingLevel);
        Assert.Equal(["Password Management Policy", "4. Policy Review"], marker.HeadingPath);
        Assert.DoesNotContain(content.Blocks, b => b.Type == ContentBlockType.Heading && b.Text.StartsWith("End of", StringComparison.Ordinal));
        Assert.All(chunks, c => Assert.DoesNotContain(c.Structure.Sections, s => s.Heading?.StartsWith("End of", StringComparison.Ordinal) == true));
        ChunkDraft last = chunks[^1];
        Assert.EndsWith("End of Policy — POL-SEC-001", last.Text, StringComparison.Ordinal);
        Assert.Matches("^Page \\d, Section “4. Policy Review”$", Pipeline.Reference(last));
        Pipeline.AssertInvariants(content, chunks, Pipeline.Defaults);
    }

    [Fact]
    public void SeveralMetadataFieldsOnOneLineAreDetectedAndKeptOnTheirLines()
    {
        var (content, chunks) = Observed();
        Assert.Equal(new DetectedDocumentMetadata("Password Management Policy", "POL-SEC-001", "1.0"), content.Metadata);
        NormalizedBlock metadata = Assert.Single(content.Blocks, b => b.Text.StartsWith("Policy ID:", StringComparison.Ordinal));
        Assert.Equal("Policy ID: POL-SEC-001 Version: 1.0\nClassification: Internal", metadata.Text); // nothing rewritten

        // The owner's expected embedding context for this document (system version 2, category "Security").
        ChunkDraft requirements = chunks.Single(c => c.SectionHeading == "2. Password Requirements");
        string header = EmbeddingInput.Header(new EmbeddingContext("Password Management Policy", "Security", 2,
            content.Metadata.DeclaredIdentifier, content.Metadata.DeclaredVersion), requirements.HeadingPath, requirements.Structure, content.Metadata.Title);
        Assert.Equal(
            "Document: Password Management Policy\n" +
            "Document identifier: POL-SEC-001\n" +
            "Category: Security\n" +
            "Version: 2 (the document states version 1.0)\n" +
            "Section: 2. Password Requirements", header);
    }

    [Theory]
    [InlineData("End of Policy")]
    [InlineData("End of Policy — POL-SEC-001")]
    [InlineData("End of Policy – POL-SEC-001")]
    [InlineData("End of Policy - POL-SEC-001")]
    [InlineData("END OF POLICY: POL-SEC-001")]
    [InlineData("End of Policy POL-SEC-001")]
    [InlineData("End of Policy (POL-SEC-001 v2.0)")]
    [InlineData("End of Document")]
    [InlineData("End of the Document.")]
    [InlineData("End of Procedure")]
    [InlineData("End of Standard v2.1")]
    [InlineData("*** End of Document ***")]
    [InlineData("— End of Policy —")]
    [InlineData("نهاية السياسة")]
    [InlineData("نهاية السياسة — POL-AR-1")]
    public void EndMarkerVariationsAreRecognised(string text) => Assert.True(StructureRules.IsEndMarker(text), text);

    [Theory]
    [InlineData("End of Policy Review")]
    [InlineData("End of Policy Review — 2026")]
    [InlineData("End-user devices")]
    [InlineData("End of Year Procedures")]
    [InlineData("Endpoint protection")]
    [InlineData("End of policy exceptions must be approved by the CISO.")]
    [InlineData("Ending a remote session")]
    [InlineData("Appendix B — End of Life Systems")]
    public void HeadingsAndSentencesThatMentionEndAreNotMarkers(string text) => Assert.False(StructureRules.IsEndMarker(text), text);

    [Theory]
    [InlineData("Policy ID: POL-SEC-001 Version: 1.0", "POL-SEC-001", "1.0")]
    [InlineData("Policy ID : POL-SEC-001    Version : 1.0", "POL-SEC-001", "1.0")]
    [InlineData("Document ID: DOC-42 | Revision: 3", "DOC-42", "3")]
    [InlineData("Reference Number: REF-2026-07; Rev.: 4", "REF-2026-07", "4")]
    [InlineData("Policy No.: POL-7 Ver.: 2", "POL-7", "2")]
    [InlineData("Document Number: SEC-STD-9", "SEC-STD-9", null)]
    [InlineData("Effective date: 1 March 2026 Version: 1.2", null, "1.2")]
    [InlineData("Version: 3.0", null, "3.0")]
    [InlineData("Rev. 3", null, "3")]
    [InlineData("رقم السياسة: AR-12 الإصدار: 2.0", "AR-12", "2.0")]
    [InlineData("Classification: Internal", null, null)]
    [InlineData("Version: see the change log", null, null)]
    [InlineData("Policy ID: TBD", null, null)]
    [InlineData("This policy replaces document ID: OLD-1 and version: 3.", null, null)]
    [InlineData("Supersedes the 2024 edition. Policy ID: POL-9", null, null)]
    [InlineData("Users must apply version 2.1 of the baseline.", null, null)]
    public void MetadataFieldsAreReadConservatively(string line, string? identifier, string? version)
    {
        Assert.Equal(identifier, StructureRules.DeclaredIdentifier(line));
        Assert.Equal(version, StructureRules.DeclaredVersion(line));
    }

    [Fact]
    public void MetadataTablesWithSeveralPairsPerRowAreRead()
    {
        NormalizedContent content = ContentAssembler.Assemble(
        [
            new RawBlock(ContentBlockType.Heading, "Fictional Logging Standard", HeadingLevel: 1, IsDocumentTitle: true),
            new RawBlock(ContentBlockType.TableRow, "Document Number | STD-LOG-3 | Revision | 5", TableIndex: 1, RowIndex: 1),
            new RawBlock(ContentBlockType.Heading, "1. Scope", HeadingLevel: 2),
            new RawBlock(ContentBlockType.Paragraph, "Policy ID: BODY-1 Version: 9.9"), // body text is never metadata
        ], Pipeline.Limits);
        Assert.Equal(new DetectedDocumentMetadata("Fictional Logging Standard", "STD-LOG-3", "5"), content.Metadata);
    }
}
