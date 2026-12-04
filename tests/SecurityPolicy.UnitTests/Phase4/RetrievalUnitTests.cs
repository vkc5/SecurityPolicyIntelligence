using System.Text.RegularExpressions;
using SecurityPolicy.Application.Ai;
using SecurityPolicy.Application.Assistant;
using SecurityPolicy.Application.Indexing;
using SecurityPolicy.Application.Retrieval;
using SecurityPolicy.Domain.Processing;
using SecurityPolicy.Infrastructure.Ai;

namespace SecurityPolicy.UnitTests.Phase4;

/// <summary>Query analysis, exact identifier patterns, fusion, noise rules, neighbours, token bounds, configuration.</summary>
public sealed class RetrievalUnitTests
{
    // The identifier patterns are PostgreSQL AREs; the constructs used (classes, alternation, \n, \() behave the same in .NET.
    private static bool Text(QueryIdentifier id, string text) => Regex.IsMatch(text, id.TextPattern);

    private static bool Heading(QueryIdentifier id, string heading) => id.HeadingPattern is { } p && Regex.IsMatch(heading, p);

    [Fact]
    public void ControlIdentifierMatchesExactlyAndNeverItsSiblings()
    {
        QueryIdentifier ac2 = Assert.Single(QueryAnalyzer.Analyze("What does AC-2 require?").Identifiers);
        Assert.Equal(IdentifierKind.Control, ac2.Kind);
        Assert.Equal("AC-2", ac2.Display);
        Assert.True(Text(ac2, "See AC-2 for account management."));
        Assert.True(Text(ac2, "Related Controls: AC-2, AC-3."));
        Assert.False(Text(ac2, "AC-20 USE OF EXTERNAL SYSTEMS"));
        Assert.False(Text(ac2, "AC-21 INFORMATION SHARING"));
        Assert.False(Text(ac2, "SAC-2 is not a control"));
        Assert.True(Heading(ac2, "AC-2 ACCOUNT MANAGEMENT"));
        Assert.False(Heading(ac2, "AC-20 USE OF EXTERNAL SYSTEMS"));
        Assert.False(Heading(ac2, "AC-2(3) DISABLE ACCOUNTS"));
    }

    [Fact]
    public void EnhancementIsDistinctFromItsParentAndFromOtherEnhancements()
    {
        QueryIdentifier id = Assert.Single(QueryAnalyzer.Analyze("Explain AC-2(13).").Identifiers);
        Assert.Equal(IdentifierKind.ControlEnhancement, id.Kind);
        Assert.Equal("AC-2(13)", id.Display);
        Assert.True(Text(id, "Baselines: AC-2(13) and AC-3."));
        Assert.True(Text(id, "AC-2 (13) in text"));
        Assert.False(Text(id, "AC-2(1) AUTOMATED SYSTEM ACCOUNT MANAGEMENT"));
        Assert.False(Text(id, "AC-20(13) not real"));
        Assert.NotNull(id.StructuralTextPattern);
        Assert.Matches(id.StructuralTextPattern!, "control text.\n(13) ACCOUNT MANAGEMENT | DISABLE ACCOUNTS FOR HIGH-RISK INDIVIDUALS");
        Assert.DoesNotMatch(id.StructuralTextPattern!, "see item (13) above");
        Assert.Matches(id.ParentHeadingPattern!, "AC-2 ACCOUNT MANAGEMENT");
        Assert.DoesNotMatch(id.ParentHeadingPattern!, "AC-20 USE OF EXTERNAL SYSTEMS");
    }

    [Theory]
    [InlineData("What is PR.AA-01?", "PR.AA-01", IdentifierKind.FrameworkOutcome)]
    [InlineData("what is gv.rm-01", "GV.RM-01", IdentifierKind.FrameworkOutcome)]
    [InlineData("Explain the GV.RM category", "GV.RM", IdentifierKind.FrameworkOutcome)]
    [InlineData("What does POL-SEC-002 say?", "POL-SEC-002", IdentifierKind.DocumentIdentifier)]
    [InlineData("What does Section 4.2 require?", "4.2", IdentifierKind.Section)]
    [InlineData("Show annex A.5.1", "A.5.1", IdentifierKind.Section)]
    [InlineData("ما هو البند 3.1؟", "3.1", IdentifierKind.Section)]
    [InlineData("Describe IA-5(1)", "IA-5(1)", IdentifierKind.ControlEnhancement)]
    public void IdentifiersAreRecognisedAndNormalised(string question, string display, IdentifierKind kind)
    {
        QueryIdentifier id = Assert.Single(QueryAnalyzer.Analyze(question).Identifiers);
        Assert.Equal(display, id.Display);
        Assert.Equal(kind, id.Kind);
    }

    [Fact]
    public void FrameworkOutcomeDoesNotMatchNeighbouringNumbers()
    {
        QueryIdentifier id = Assert.Single(QueryAnalyzer.Analyze("PR.AA-01").Identifiers);
        Assert.True(Text(id, "PR.AA-01: Identities and credentials"));
        Assert.False(Text(id, "PR.AA-010"));
        Assert.False(Text(id, "XPR.AA-01"));
    }

    [Theory]
    [InlineData("What is the minimum password length?")]
    [InlineData("Is version 2.0 current?")]
    [InlineData("The 12-character rule")]
    public void OrdinaryQuestionsHaveNoIdentifiers(string question) =>
        Assert.Empty(QueryAnalyzer.Analyze(question).Identifiers);

    [Fact]
    public void SearchTermsContainOnlyLettersAndDigitsSoTheyCannotBecomeQueryOperators()
    {
        IReadOnlyList<string> terms = QueryAnalyzer.SearchTerms("passwords' | !rotation & (x) <-> 'drop'; كلمة_المرور");
        Assert.All(terms, t => Assert.True(t.All(char.IsLetterOrDigit), t));
        Assert.Contains("passwords", terms);
        Assert.Contains("كلمة", terms);
        Assert.True(QueryAnalyzer.SearchTerms(string.Join(' ', Enumerable.Range(0, 100).Select(i => "w" + i))).Count <= QueryAnalyzer.MaximumSearchTerms);
    }

    [Theory]
    [InlineData("ما هو الحد الأدنى لطول كلمة المرور؟", true)]
    [InlineData("What does PR.AA-05 mean?", false)]
    [InlineData("ماذا تعني الفئة PR.AA-05 في إطار الأمن السيبراني؟", true)]
    public void LanguageIsDetectedByScript(string question, bool arabic) => Assert.Equal(arabic, QueryAnalyzer.IsArabic(question));

    [Fact]
    public void ArabicIndicDigitsAreNormalisedForAnalysisOnly() =>
        Assert.Equal("Section 4.2", QueryAnalyzer.Normalize("Section  ٤.٢"));

    [Fact]
    public void EscapeRejectsCharactersOutsideIdentifiers()
    {
        Assert.Equal(@"AC-2\(3\)", QueryAnalyzer.Escape("AC-2(3)"));
        Assert.Throws<ArgumentException>(() => QueryAnalyzer.Escape("AC-2'; DROP"));
    }

    [Fact]
    public void ReciprocalRankFusionRewardsAgreementBetweenLists()
    {
        double both = RankFusion.Score(3, 3, null, 1, 1, 1.5, 60);
        double semanticFirstOnly = RankFusion.Score(1, null, null, 1, 1, 1.5, 60);
        Assert.True(both > semanticFirstOnly);
        Assert.Equal(1.5 / 61, RankFusion.Score(null, null, 1, 1, 1, 1.5, 60), 10);
        Assert.Equal(0, RankFusion.Score(null, null, null, 1, 1, 1.5, 60));
    }

    [Fact]
    public void DefinitiveIdentifierMatchesArePinnedFirstButLimited()
    {
        ScopeEntry scope = Scope();
        var mentions = Enumerable.Range(0, 3).Select(i => new RetrievalCandidate(Chunk(i), scope) { FusedScore = 0.05, IdentifierStrength = 1.1 }).ToList();
        var definitions = Enumerable.Range(10, 5).Select(i => new RetrievalCandidate(Chunk(i), scope) { FusedScore = 0.01 + i / 1000.0, IdentifierStrength = 3.0 }).ToList();
        List<RetrievalCandidate> ordered = RankFusion.Order([.. mentions, .. definitions], pinned: 3);
        Assert.Equal([14, 13, 12], ordered.Take(3).Select(c => c.Chunk.ChunkIndex));
        Assert.All(ordered.Take(3), c => Assert.True(c.Pinned));
        Assert.All(ordered.Skip(3), c => Assert.False(c.Pinned));
        Assert.Equal(mentions.Select(m => m.Chunk.Id).ToHashSet(), ordered.Skip(3).Take(3).Select(c => c.Chunk.Id).ToHashSet());
        Assert.Equal(8, ordered.Count);
        Assert.DoesNotContain(RankFusion.Order(mentions, 3), c => c.Pinned);
        var fresh = Enumerable.Range(20, 2).Select(i => new RetrievalCandidate(Chunk(i), scope) { FusedScore = 0.02, IdentifierStrength = 3.0 }).ToList();
        Assert.DoesNotContain(RankFusion.Order(fresh, 0), c => c.Pinned);
    }

    [Fact]
    public void NoiseIsDownRankedUnlessTheQuestionAsksForIt()
    {
        // Phase 3 normalizes dot leaders to a single ellipsis: "1. Introduction … 3".
        ChunkRecord contents = Chunk(0, text: "1. Introduction … 3\n2. Scope … 4\n3. Roles … 5\n4. Policy … 6");
        (double m, string? reason) = NoiseClassifier.Classify(contents, questionAsksForFurniture: false, 0.35);
        Assert.Equal(0.35, m);
        Assert.Equal("Contents page", reason);
        Assert.Equal(1, NoiseClassifier.Classify(contents, questionAsksForFurniture: true, 0.35).Multiplier);
        Assert.True(QueryAnalyzer.AsksForFurniture("Show me the table of contents"));
        Assert.False(QueryAnalyzer.AsksForFurniture("How do I report an incident?"));

        ChunkRecord references = Chunk(1, headingPath: ["NIST SP 800-53", "REFERENCES"]);
        Assert.Equal("Reference list or index", NoiseClassifier.Classify(references, false, 0.35).Reason);
        ChunkRecord body = Chunk(2, headingPath: ["Policy", "2. Password Requirements"]);
        Assert.Equal(1, NoiseClassifier.Classify(body, false, 0.35).Multiplier);
    }

    [Fact]
    public void NeighboursStayInsideTheSameSection()
    {
        var section = new ChunkSection(["Policy", "3. Changes"], 2, 5, 12, 400, 6, 8, 100, 300, 1, 1, null, null, 200, false, false);
        ChunkRecord middle = Chunk(1, structure: new ChunkStructure(100, 0, [section], []), firstBlock: 6, lastBlock: 8);
        Assert.True(Neighbours.StartsMidSection(middle));
        Assert.True(Neighbours.SectionContinuesAfter(middle));
        ChunkRecord next = Chunk(2, structure: new ChunkStructure(300, 0, [section with { FirstBlockIndex = 9, LastBlockIndex = 11 }], []), firstBlock: 9, lastBlock: 11);
        Assert.True(Neighbours.ShareSection(middle, next));
        var other = new ChunkSection(["Policy", "4. Lockout"], 2, 12, 15, 100, 12, 14, 300, 400, 1, 1, null, null, 100, false, false);
        Assert.False(Neighbours.ShareSection(middle, Chunk(3, structure: new ChunkStructure(300, 0, [other], []))));
        Assert.False(Neighbours.ShareSection(middle, next with { ResultId = Guid.NewGuid() }));
    }

    [Fact]
    public void SentencePieceBoundCoversNormalisationExpansion()
    {
        Assert.Equal(7, TokenBudget.SentencePieceUpperBound("abcde"));
        // U+FDFA expands to 18 characters under NFKC; the bound must count the expanded form.
        Assert.True(TokenBudget.SentencePieceUpperBound(((char)0xFDFA).ToString()) >= 18);
        Assert.True(TokenBudget.GenerationEstimate(new string('x', 4000)) > 0);
    }

    [Fact]
    public void ContextFingerprintChangesWhenDocumentFactsChange()
    {
        string a = EmbeddingJobs.Fingerprint("Password Policy", "Security", 2, "POL-1", "1.0", null);
        Assert.Equal(a, EmbeddingJobs.Fingerprint("Password Policy", "Security", 2, "POL-1", "1.0", null));
        Assert.NotEqual(a, EmbeddingJobs.Fingerprint("Password Policy (renamed)", "Security", 2, "POL-1", "1.0", null));
        Assert.NotEqual(a, EmbeddingJobs.Fingerprint("Password Policy", "Standards", 2, "POL-1", "1.0", null));
        Assert.NotEqual(a, EmbeddingJobs.Fingerprint("Password Policy", "Security", 3, "POL-1", "1.0", null));
        Assert.Matches("^[0-9a-f]{64}$", a);
    }

    [Theory]
    [InlineData("And what about contractors?", "How quickly must leavers lose access?", true)]
    [InlineData("What about it?", "Backup retention?", true)]
    [InlineData("What does AC-20 require?", "What does AC-2 require?", false)]
    [InlineData("How must restricted information be encrypted when sent outside the company?", "Backups?", false)]
    public void FollowUpQuestionsAreSearchedWithTheirContext(string question, string previous, bool combined) =>
        Assert.Equal(combined, FollowUp.RetrievalQuery(question, previous).Contains(previous, StringComparison.Ordinal));

    [Fact]
    public void TestEmbeddingsAreDeterministicUnitVectors()
    {
        float[] a = TestEmbeddingProvider.Vector("Passwords must be at least 12 characters", 64);
        Assert.Equal(a, TestEmbeddingProvider.Vector("Passwords must be at least 12 characters", 64));
        Assert.Equal(1.0, Math.Sqrt(a.Sum(v => (double)v * v)), 4);
        Assert.NotEqual(a, TestEmbeddingProvider.Vector("Backups are retained for 35 days", 64));
    }

    // ---- configuration ----

    private static IReadOnlyList<string> Validate(Action<AiOptions> change)
    {
        var options = new AiOptions { Enabled = true };
        change(options);
        var result = new AiOptionsValidator().Validate(null, options);
        return result.Failed ? result.Failures.ToList() : [];
    }

    [Fact]
    public void DefaultConfigurationIsValid() => Assert.Empty(Validate(_ => { }));

    [Theory]
    [InlineData("http://ai.example.com:11434")]
    [InlineData("http://10.0.0.5:11434")]
    public void NonLoopbackEndpointsNeedAnExplicitOptIn(string url)
    {
        Assert.Contains(Validate(o => o.Ollama.BaseUrl = url), e => e.Contains("loopback", StringComparison.Ordinal));
        Assert.Empty(Validate(o => { o.Ollama.BaseUrl = url; o.Ollama.AllowNonLoopbackEndpoint = true; }));
    }

    [Theory]
    [InlineData("http://user:secret@127.0.0.1:11434")]
    [InlineData("ftp://127.0.0.1")]
    [InlineData("not a url")]
    public void InvalidEndpointsAreRejected(string url) => Assert.NotEmpty(Validate(o => o.Ollama.BaseUrl = url));

    [Theory]
    [InlineData("gpt-oss:120b-cloud")]
    [InlineData("deepseek-v4.1:cloud")]
    public void CloudModelsAreRejected(string model) =>
        Assert.Contains(Validate(o => o.Generation.Model = model), e => e.Contains("cloud", StringComparison.Ordinal));

    [Fact]
    public void TestProvidersRequireExplicitPermission()
    {
        Assert.NotEmpty(Validate(o => o.Embedding.Provider = AiOptions.TestProvider));
        Assert.Empty(Validate(o => { o.Embedding.Provider = AiOptions.TestProvider; o.AllowTestProviders = true; }));
        Assert.NotEmpty(Validate(o => o.Generation.Provider = "OpenAI"));
    }

    [Fact]
    public void ContextWindowMustFitEvidenceAnswerAndInstructions() =>
        Assert.Contains(Validate(o => { o.Generation.ContextTokens = 4096; o.Retrieval.ContextTokenBudget = 6000; }),
            e => e.Contains("ContextTokens", StringComparison.Ordinal));

    [Fact]
    public void EmbeddingSpaceIdentifiesProviderModelAndDimensions() =>
        Assert.Equal("ollama/bge-m3/1024", new EmbeddingOptions().Space);

    [Fact]
    public void RetryDelayGrowsExponentiallyAndIsBounded()
    {
        var o = new IndexingOptions { RetryDelaySeconds = 30 };
        Assert.Equal(TimeSpan.FromSeconds(30), o.RetryDelayFor(1));
        Assert.Equal(TimeSpan.FromSeconds(60), o.RetryDelayFor(2));
        Assert.Equal(TimeSpan.FromSeconds(120), o.RetryDelayFor(3));
        Assert.True(o.RetryDelayFor(20) <= TimeSpan.FromHours(1));
    }

    // ---- helpers ----

    internal static ScopeEntry Scope(string title = "Password Management Policy", Guid? resultId = null) =>
        new(Guid.NewGuid(), title, "Security", Guid.NewGuid(), 2, resultId ?? Guid.NewGuid(), 1, "POL-SEC-001", "2.0", title, "application/pdf", 10);

    internal static ChunkRecord Chunk(int index, string text = "Passwords must be at least 12 characters long.", string[]? headingPath = null,
        ChunkStructure? structure = null, int firstBlock = 0, int lastBlock = 0, Guid? resultId = null) =>
        new(Guid.NewGuid(), resultId ?? Guid.Empty, Guid.NewGuid(), Guid.NewGuid(), 1, index, text, 20, headingPath?.LastOrDefault(),
            headingPath ?? ["Password Management Policy", "2. Password Requirements"], 1, 1, firstBlock, lastBlock, null, null, 0, text.Length,
            new string('a', 64), structure);
}
