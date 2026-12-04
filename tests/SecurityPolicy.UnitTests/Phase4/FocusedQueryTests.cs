using SecurityPolicy.Application.Retrieval;

namespace SecurityPolicy.UnitTests.Phase4;

/// <summary>
/// Retrieval inside named (focused) documents: their names are shared by every chunk, so they are removed from the
/// search text (the original wording is kept as an additional formulation by the retrieval service), and extra
/// formulations that only name the document are dropped.
/// </summary>
public sealed class FocusedQueryTests
{
    private static readonly ScopeEntry Csf = RetrievalUnitTests.Scope("The NIST Cybersecurity Framework (CSF) 2.0") with
    {
        PublicationIdentifier = "NIST CSWP 29",
        AlternativeIdentifiers = ["CSF 2.0"],
        DeclaredIdentifier = null,
        DetectedTitle = null
    };

    [Theory]
    [InlineData("What are the Functions of The NIST Cybersecurity Framework (CSF) 2.0?", "What are the Functions?")]
    [InlineData("What does CSF 2.0 say about supply chain risk management?", "What does say about supply chain risk management?")]
    public void FocusedNamesAreRemovedFromTheSearchText(string query, string expected) =>
        Assert.Equal(expected, RetrievalService.WithoutFocusedNames(query, [Csf]));

    [Fact]
    public void AQueryThatWouldBecomeEmptyIsKept() =>
        Assert.Equal("The NIST Cybersecurity Framework (CSF) 2.0", RetrievalService.WithoutFocusedNames("The NIST Cybersecurity Framework (CSF) 2.0", [Csf]));

    [Fact]
    public void FormulationsThatOnlyNameTheDocumentAreDropped()
    {
        List<string> queries = RetrievalService.WithoutNameOnlyQueries(
            ["What are the CSF 2.0 Functions?", "The NIST Cybersecurity Framework (CSF) 2.0", "NIST Cybersecurity Framework 2.0 Functions"], [Csf]);
        Assert.Equal(["What are the CSF 2.0 Functions?", "NIST Cybersecurity Framework 2.0 Functions"], queries); // the question itself is never dropped
    }

    [Fact]
    public void EditionWordsDoNotGroundADocument()
    {
        ScopeEntry ssdf = RetrievalUnitTests.Scope("Secure Software Development Framework (SSDF) Version 1.1") with { DeclaredIdentifier = null };
        Assert.False(DocumentReferences.IsGrounded(ssdf, DocumentReferences.Normalize("which one is new compared to version 1.1 of the framework")));
        Assert.True(DocumentReferences.IsGrounded(ssdf, DocumentReferences.Normalize("what changed in the secure software development framework")));
    }
}
