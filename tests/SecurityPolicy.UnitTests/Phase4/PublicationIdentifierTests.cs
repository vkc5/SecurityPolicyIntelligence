using SecurityPolicy.Application.Assistant;
using SecurityPolicy.Application.Retrieval;
using SecurityPolicy.Domain.Documents;

namespace SecurityPolicy.UnitTests.Phase4;

/// <summary>
/// Publication identifiers (generic recognition from administrator metadata; no publication-specific rules). The
/// identifiers below are only examples of real naming patterns; any uploaded publication is handled the same way.
/// </summary>
public sealed class PublicationIdentifierTests
{
    private static ScopeEntry Entry(string title, string? identifier, params string[] alternatives) =>
        RetrievalUnitTests.Scope(title) with { PublicationIdentifier = identifier, AlternativeIdentifiers = alternatives, DeclaredIdentifier = null };

    private static readonly ScopeEntry Controls = Entry("Security and Privacy Controls for Information Systems and Organizations", "NIST SP 800-53 Rev. 5");
    private static readonly ScopeEntry Assessment = Entry("Assessing Security and Privacy Controls in Information Systems and Organizations", "NIST SP 800-53A Rev. 5");
    private static readonly ScopeEntry Incident = Entry("Incident Response Recommendations and Considerations for Cybersecurity Risk Management", "NIST SP 800-61 Rev. 3", "SP 800-61r3");
    private static readonly ScopeEntry Tls = Entry("Recommendations for Secure Use of TLS and DTLS", "RFC 9325");
    private static readonly ScopeEntry Ecc = Entry("Essential Cybersecurity Controls", "ECC-2:2024");
    private static readonly ScopeEntry Csf = Entry("The NIST Cybersecurity Framework (CSF) 2.0", "NIST CSWP 29", "CSF 2.0", "NIST Cybersecurity Framework 2.0");
    private static readonly ScopeEntry Cvss = Entry("Common Vulnerability Scoring System version 4.0", "CVSS v4.0");
    private static readonly ScopeEntry Policy = Entry("Password Management Policy", null);
    private static readonly RetrievalScope Scope = new([Controls, Assessment, Incident, Tls, Ecc, Csf, Cvss, Policy]);

    private static Guid[] Found(string text) => [.. PublicationIdentifiers.Find(text, Scope).Select(m => m.DocumentId)];

    [Theory]
    [InlineData("What does AC-7 require in NIST SP 800-53?")]
    [InlineData("what does sp 800-53 say about account management")]
    [InlineData("In 800-53 rev 5, what is AC-2?")]
    [InlineData("SP800-53 Revision 5 AC-2")]
    [InlineData("NIST Special Publication 800-53 control AC-17")]
    [InlineData("SP 800‑53 (non-breaking hyphen)")]
    public void SpellingsOfAnIdentifierFindThePublication(string question) =>
        Assert.Equal([Controls.DocumentId], Found(question));

    [Fact]
    public void ALetterSuffixNamesADifferentPublication()
    {
        Assert.Equal([Assessment.DocumentId], Found("What are the assessment objectives in SP 800-53A for AC-7?"));
        Assert.Empty(Found("SP 800-530 and RFC 93251 are different numbers"));
    }

    [Theory]
    [InlineData("What does RFC 9325 say about TLS 1.0?", "RFC 9325")]
    [InlineData("rfc9325 tls versions", "rfc9325")]
    [InlineData("Which domains does ECC-2:2024 have?", "ECC-2:2024")]
    [InlineData("What are the functions of CSF 2.0?", "CSF 2.0")]
    [InlineData("csf 2 functions", "csf 2")]
    [InlineData("What are the CVSS 4.0 supplemental metrics?", "CVSS 4.0")]
    [InlineData("CVSS v4.0 nomenclature", "CVSS v4.0")]
    [InlineData("What does SP 800-61r3 say?", "SP 800-61r3")]
    public void TheMentionIsReportedAsWritten(string question, string mention) =>
        Assert.Equal(mention, Assert.Single(PublicationIdentifiers.Find(question, Scope)).Mention);

    [Fact]
    public void ARequestedRevisionOtherThanTheOneHeldIsDetected()
    {
        PublicationMention older = Assert.Single(PublicationIdentifiers.Find("What were the phases in SP 800-61 Rev. 2?", Scope));
        Assert.Equal((Incident.DocumentId, "2", "3", true), (older.DocumentId, older.RequestedRevision, older.DocumentRevision, older.IsOtherRevision));

        PublicationMention same = Assert.Single(PublicationIdentifiers.Find("What does SP 800-61 Revision 3 recommend?", Scope));
        Assert.False(same.IsOtherRevision);
        Assert.False(Assert.Single(PublicationIdentifiers.Find("What does SP 800-61 recommend?", Scope)).IsOtherRevision);
    }

    [Theory]
    [InlineData("What does AC-2 require?")]                         // control identifier
    [InlineData("Passwords must be at least 15 characters.")]       // requirement value
    [InlineData("Is TLS 1.2 required?")]                            // protocol version
    [InlineData("What changed in version 2 of the policy?")]        // document version number
    [InlineData("What does 03.05.07 require?")]                     // control identifier (numeric)
    [InlineData("the 800 employees and 53 contractors")]            // unrelated numbers
    public void OtherIdentifiersAndNumbersAreNotPublications(string text)
    {
        Assert.Empty(Found(text));
        Assert.Empty(PublicationIdentifiers.FindUnavailable(text, Scope));
    }

    [Theory]
    [InlineData("What does NIST SP 800-999 say about quantum firewalls?", "SP 800-999")]
    [InlineData("What does RFC 1234 require?", "RFC 1234")]
    [InlineData("What does ISO 27001:2022 Annex A require?", "ISO 27001:2022")]
    [InlineData("Summarize FIPS 140-3", "FIPS 140-3")]
    public void UnknownStandardsPublicationsAreReportedAsUnavailable(string question, string mention) =>
        Assert.Equal([mention], PublicationIdentifiers.FindUnavailable(question, Scope));

    [Fact]
    public void PublicationsInScopeOrNamedByTitleAreNotUnavailable()
    {
        Assert.Empty(PublicationIdentifiers.FindUnavailable("Compare SP 800-53 Rev. 5 and RFC 9325", Scope));
        Assert.Empty(PublicationIdentifiers.FindUnavailable("What were the phases in SP 800-61 Rev. 2?", Scope)); // other revision, same publication
        var titled = new RetrievalScope([Entry("RFC 9116: A File Format to Aid in Security Vulnerability Disclosure", null)]);
        Assert.Empty(PublicationIdentifiers.FindUnavailable("Which fields does RFC 9116 require?", titled));
    }

    [Fact]
    public void ARestrictedPublicationOutsideTheCallersScopeIsUnavailableWithoutRevealingIt()
    {
        var employeeScope = new RetrievalScope([Tls, Policy]); // SP 800-53 not readable by this caller
        Assert.Empty(PublicationIdentifiers.Find("What does SP 800-53 require for AC-2?", employeeScope));
        Assert.Equal(["SP 800-53"], PublicationIdentifiers.FindUnavailable("What does SP 800-53 require for AC-2?", employeeScope));
    }

    [Fact]
    public void RemoveMentionsHidesOnlyTheIdentifierNumbers()
    {
        string text = PublicationIdentifiers.RemoveMentions("NIST SP 800-53 control AC-7 locks the account after 5 attempts.", [Controls]);
        Assert.DoesNotContain("800", text, StringComparison.Ordinal);
        Assert.Contains("AC-7", text, StringComparison.Ordinal);
        Assert.Contains("5 attempts", text, StringComparison.Ordinal);
        Assert.Equal("Rev. 5 of publication", PublicationIdentifiers.RemoveMentions("Rev. 5 of RFC 9325", [Tls]));
    }

    [Fact]
    public void DocumentReferencesUseIdentifiersForFocusAndGrounding()
    {
        Assert.Contains(Incident.DocumentId, DocumentReferences.Detect("What does SP 800-61 say about preparation?", Scope));
        Assert.True(DocumentReferences.IsGrounded(Tls, DocumentReferences.Normalize("earlier: what does rfc 9325 say")));
        Assert.False(DocumentReferences.IsGrounded(Tls, DocumentReferences.Normalize("what does rfc 9116 say")));
    }

    [Fact]
    public void TheValidatorDoesNotTreatACitedPublicationsIdentifierAsAValue()
    {
        var evidence = new EvidenceItem("S1", RetrievalUnitTests.Chunk(0,
            "AC-7 UNSUCCESSFUL LOGON ATTEMPTS a. Enforce a limit of [Assignment: organization-defined number] consecutive invalid logon attempts by a user during a [Assignment: organization-defined time period]"),
            Controls, false, 40);
        Assert.True(AnswerValidator.CheckSupport("Control AC-7 in NIST SP 800-53 requires enforcing a limit of consecutive invalid logon attempts.", [evidence]).Supported);
        // A value that is not in the evidence is still rejected, even though "5" is part of the identifier "Rev. 5".
        (bool supported, _, string? reason) = AnswerValidator.CheckSupport("Under SP 800-53 Rev. 5, AC-7 locks the account after 5 invalid logon attempts.", [evidence]);
        Assert.False(supported);
        Assert.Contains("5", reason, StringComparison.Ordinal);
        // The identifier of a publication that is not cited is not excused either.
        Assert.False(AnswerValidator.CheckSupport("RFC 9325 requires a limit of consecutive invalid logon attempts.", [evidence]).Supported);
    }

    [Fact]
    public void DocumentsValidateAndNormalizeTheirIdentifiers()
    {
        var document = new Document("Title", null, Guid.NewGuid(), Guid.NewGuid(), DocumentClassification.Internal, DateTimeOffset.UtcNow);
        document.SetPublicationIdentifiers("  NIST SP 800-61 Rev. 3 ", ["SP 800-61r3", "sp 800-61r3", " ", "NIST SP 800-61 Rev. 3"], DateTimeOffset.UtcNow);
        Assert.Equal("NIST SP 800-61 Rev. 3", document.PublicationIdentifier);
        Assert.Equal(["SP 800-61r3"], document.AlternativeIdentifiers); // duplicates (any case), blanks and the primary removed

        Assert.ThrowsAny<ArgumentException>(() => document.SetPublicationIdentifiers(new string('x', 101), null, DateTimeOffset.UtcNow));
        Assert.ThrowsAny<ArgumentException>(() => document.SetPublicationIdentifiers("RFC 1", Enumerable.Range(0, 11).Select(i => "Alias " + i), DateTimeOffset.UtcNow));
        Assert.ThrowsAny<ArgumentException>(() => document.SetPublicationIdentifiers(null, ["Alias"], DateTimeOffset.UtcNow));

        document.SetPublicationIdentifiers(null, null, DateTimeOffset.UtcNow);
        Assert.Null(document.PublicationIdentifier);
        Assert.Empty(document.AlternativeIdentifiers);
    }

    [Theory]
    [InlineData("#StopRansomware Guide", "CISA")]
    [InlineData("Cyber Security: Small Business Guide", "NCSC")]
    [InlineData("A File Format to Aid in Security Vulnerability Disclosure", "RFC 9116")]
    public void ExternalPublicationsAreLabelledAsSuch(string title, string identifier) =>
        Assert.True(SourceKinds.IsExternalFramework(Entry(title, identifier), null));

    [Fact]
    public void UnrecognizedDocumentsAreNotLabelledAsTheOrganizations()
    {
        Assert.False(SourceKinds.IsExternalFramework(Policy, null));
        Assert.Equal("document in the organization's library", SourceKinds.Describe(false));
    }
}
