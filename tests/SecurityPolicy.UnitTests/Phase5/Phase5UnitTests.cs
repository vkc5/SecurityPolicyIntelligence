using System.Text;
using SecurityPolicy.Application.Auth;
using SecurityPolicy.Application.Documents;
using SecurityPolicy.Application.Evaluation;
using SecurityPolicy.Application.Search;
using SecurityPolicy.Application.Security;
using SecurityPolicy.Domain.Ai;
using SecurityPolicy.Domain.Evaluation;
using SecurityPolicy.Domain.Identity;
using SecurityPolicy.Domain.Notifications;
using SecurityPolicy.Infrastructure.Security;
using SecurityPolicy.UnitTests.Phase4;

namespace SecurityPolicy.UnitTests.Phase5;

/// <summary>TOTP (RFC 6238 vectors), Base32, recovery codes and the MFA login challenge.</summary>
public sealed class MfaUnitTests
{
    private static readonly byte[] RfcKey = Encoding.ASCII.GetBytes("12345678901234567890");

    [Theory]
    [InlineData(59L, "287082")]
    [InlineData(1111111109L, "081804")]
    [InlineData(1111111111L, "050471")]
    [InlineData(1234567890L, "005924")]
    [InlineData(2000000000L, "279037")]
    [InlineData(20000000000L, "353130")]
    public void TotpMatchesRfc6238Sha1Vectors(long unixSeconds, string expected) =>
        Assert.Equal(expected, Totp.Compute(RfcKey, Totp.TimeStep(DateTimeOffset.FromUnixTimeSeconds(unixSeconds))));

    [Fact]
    public void VerifyAcceptsOneStepOfDriftAndRejectsMore()
    {
        DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        long step = Totp.TimeStep(now);
        Assert.Equal(step - 1, Totp.Verify(RfcKey, Totp.Compute(RfcKey, step - 1), now, null));
        Assert.Equal(step + 1, Totp.Verify(RfcKey, Totp.Compute(RfcKey, step + 1), now, null));
        Assert.Null(Totp.Verify(RfcKey, Totp.Compute(RfcKey, step - 2), now, null));
        Assert.Null(Totp.Verify(RfcKey, Totp.Compute(RfcKey, step + 2), now, null));
    }

    [Fact]
    public void VerifyRejectsReplayOfAnAlreadyUsedStep()
    {
        DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        long step = Totp.TimeStep(now);
        string code = Totp.Compute(RfcKey, step);
        Assert.Equal(step, Totp.Verify(RfcKey, code, now, null));
        Assert.Null(Totp.Verify(RfcKey, code, now, step));
        Assert.Null(Totp.Verify(RfcKey, Totp.Compute(RfcKey, step - 1), now, step));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("12a456")]
    [InlineData("١٢٣٤٥٦")]
    public void VerifyRejectsMalformedCodes(string? code) =>
        Assert.Null(Totp.Verify(RfcKey, code, DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), null));

    [Fact]
    public void VerifyIgnoresSpacesAndHyphensTypedByUsers()
    {
        DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        string code = Totp.Compute(RfcKey, Totp.TimeStep(now));
        Assert.NotNull(Totp.Verify(RfcKey, $" {code[..3]} {code[3..]} ", now, null));
        Assert.NotNull(Totp.Verify(RfcKey, $"{code[..3]}-{code[3..]}", now, null));
    }

    [Fact]
    public void Base32FollowsRfc4648WithoutPaddingAndRoundTrips()
    {
        Assert.Equal("MZXW6YTBOI", Base32.Encode("foobar"u8));
        Assert.Equal("MY", Base32.Encode("f"u8));
        Assert.Equal("foobar"u8.ToArray(), Base32.Decode("mzxw 6ytb oi======"));
        byte[] key = new byte[20];
        System.Security.Cryptography.RandomNumberGenerator.Fill(key);
        Assert.Equal(key, Base32.Decode(Base32.Encode(key)));
        Assert.Throws<FormatException>(() => Base32.Decode("ABC1"));
        Assert.Equal("ABCD EFGH IJ", Base32.Group("ABCDEFGHIJ"));
    }

    [Fact]
    public void AuthenticatorUriEscapesIssuerAndAccount()
    {
        string uri = Totp.AuthenticatorUri("Virtu Thinko", "a.b+c@example.test", "ABCDEF");
        Assert.StartsWith("otpauth://totp/Virtu%20Thinko:a.b%2Bc%40example.test?secret=ABCDEF&issuer=Virtu%20Thinko", uri);
        Assert.Contains("digits=6", uri);
        Assert.Contains("period=30", uri);
    }

    [Fact]
    public void RecoveryCodesAreTenUniqueUnambiguousCodes()
    {
        IReadOnlyList<string> codes = RecoveryCodes.Generate();
        Assert.Equal(10, codes.Count);
        Assert.Equal(10, codes.Distinct().Count());
        Assert.All(codes, c =>
        {
            Assert.Matches("^[A-HJ-NP-Z2-9]{5}-[A-HJ-NP-Z2-9]{5}$", c);
            Assert.True(RecoveryCodes.LooksLikeRecoveryCode(c));
        });
    }

    [Fact]
    public void RecoveryCodeHashIgnoresCaseAndSeparatorsButNotContent()
    {
        Assert.Equal(RecoveryCodes.Hash("ABCDE-FGHJK"), RecoveryCodes.Hash(" abcde fghjk "));
        Assert.NotEqual(RecoveryCodes.Hash("ABCDE-FGHJK"), RecoveryCodes.Hash("ABCDE-FGHJM"));
        Assert.Matches("^[0-9a-f]{64}$", RecoveryCodes.Hash("ABCDE-FGHJK"));
        Assert.DoesNotContain("ABCDE", RecoveryCodes.Hash("ABCDE-FGHJK"), StringComparison.OrdinalIgnoreCase);
        Assert.False(RecoveryCodes.LooksLikeRecoveryCode("123456"));
    }

    [Fact]
    public void LoginChallengeExpiresAndLocksAfterFiveFailures()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var challenge = new MfaLoginChallenge(Guid.NewGuid(), new string('a', 64), "stamp", now, TimeSpan.FromMinutes(5));
        Assert.True(challenge.IsUsable(now));
        Assert.False(challenge.IsUsable(now.AddMinutes(5)));
        for (int i = 0; i < MfaLoginChallenge.MaximumAttempts; i++)
        {
            Assert.True(challenge.IsUsable(now));
            challenge.RecordFailure();
        }

        Assert.False(challenge.IsUsable(now));
        var completed = new MfaLoginChallenge(Guid.NewGuid(), new string('b', 64), "stamp", now, TimeSpan.FromMinutes(5));
        completed.Complete(now);
        Assert.False(completed.IsUsable(now));
    }
}

/// <summary>Deterministic version comparison.</summary>
public sealed class TextDiffUnitTests
{
    [Fact]
    public void IdenticalTextHasOnlyUnchangedRows()
    {
        DiffResult result = TextDiff.Compare(["A", "B", "C"], ["A", "B", "C"]);
        Assert.All(result.Rows, r => Assert.Equal(DiffKind.Unchanged, r.Kind));
        Assert.False(result.Approximate);
    }

    [Fact]
    public void WhitespaceOnlyDifferencesAreNotChanges()
    {
        DiffResult result = TextDiff.Compare(["Passwords  must be\nlong."], ["Passwords must be long."]);
        Assert.Equal(DiffKind.Unchanged, Assert.Single(result.Rows).Kind);
    }

    [Fact]
    public void AddedRemovedAndModifiedBlocksAreDetected()
    {
        DiffResult result = TextDiff.Compare(
            ["Scope", "Passwords must be at least 12 characters long.", "Old appendix about fax machines."],
            ["Scope", "Passwords must be at least 14 characters long.", "New section on passkeys."]);
        Assert.Equal(DiffKind.Unchanged, result.Rows[0].Kind);
        DiffRow modified = Assert.Single(result.Rows, r => r.Kind == DiffKind.Modified);
        Assert.Contains(modified.Segments!, s => s.Kind == DiffKind.Removed && s.Text.Contains("12"));
        Assert.Contains(modified.Segments!, s => s.Kind == DiffKind.Added && s.Text.Contains("14"));
        Assert.Contains(result.Rows, r => r.Kind == DiffKind.Removed);
        Assert.Contains(result.Rows, r => r.Kind == DiffKind.Added);
    }

    [Fact]
    public void EveryInputBlockAppearsExactlyOnceInOrder()
    {
        string[] before = [.. Enumerable.Range(0, 60).Select(i => $"Clause {i} text {i % 7}")];
        string[] after = [.. before.Where((_, i) => i % 5 != 0).Concat(["Clause new A", "Clause new B"])];
        DiffResult result = TextDiff.Compare(before, after);
        Assert.Equal(Enumerable.Range(0, before.Length), result.Rows.Where(r => r.OldIndex is not null).Select(r => r.OldIndex!.Value));
        Assert.Equal(Enumerable.Range(0, after.Length), result.Rows.Where(r => r.NewIndex is not null).Select(r => r.NewIndex!.Value));
    }

    [Fact]
    public void ArabicTextIsComparedWordByWord()
    {
        DiffResult result = TextDiff.Compare(["يجب تغيير كلمة المرور كل 90 يوما"], ["يجب تغيير كلمة المرور كل 60 يوما"]);
        DiffRow row = Assert.Single(result.Rows);
        Assert.Equal(DiffKind.Modified, row.Kind);
        Assert.Contains(row.Segments!, s => s.Kind == DiffKind.Added && s.Text.Contains("60"));
    }

    [Fact]
    public void VeryDifferentLargeInputsAreBoundedAndFlaggedApproximate()
    {
        string[] before = [.. Enumerable.Range(0, 3000).Select(i => $"old {i}")];
        string[] after = [.. Enumerable.Range(0, 3000).Select(i => $"new {i}")];
        DiffResult result = TextDiff.Compare(before, after);
        Assert.True(result.Approximate);
        Assert.Equal(before.Length, result.Rows.Count(r => r.OldIndex is not null));
        Assert.Equal(after.Length, result.Rows.Count(r => r.NewIndex is not null));
    }

    [Fact]
    public void SummaryValidationKeepsOnlyStatementsCitingIssuedLabels()
    {
        string content = """
            {"items":[
              {"text":"Minimum length raised to 14.","changes":["C1"]},
              {"text":"Invented claim.","changes":["C9"]},
              {"text":"No reference.","changes":[]},
              {"text":"Lower-case label.","changes":["c2","C2","X3"]}
            ]}
            """;
        List<Contracts.Documents.ChangeSummaryItemResponse> items = SummaryPrompt.Validate(content, labels: 2);
        Assert.Equal(2, items.Count);
        Assert.Equal([1], items[0].Changes);
        Assert.Equal([2], items[1].Changes);
        Assert.Empty(SummaryPrompt.Validate("not json", 2));
        Assert.Empty(SummaryPrompt.Validate("""{"other":1}""", 2));
    }
}

/// <summary>Spreadsheet export protection (CWE-1236) and evaluation scoring.</summary>
public sealed class EvaluationUnitTests
{
    [Theory]
    [InlineData("=1+1")]
    [InlineData("+SUM(A1)")]
    [InlineData("-2+3")]
    [InlineData("@cmd")]
    [InlineData("\t=1")]
    [InlineData("\r=1")]
    [InlineData("   =HYPERLINK(\"http://example.test\")")]
    [InlineData("＝1+1")]
    public void CsvFieldsThatLookLikeFormulasAreNeutralized(string value) =>
        Assert.StartsWith("\"'", Csv.Field(value));

    [Fact]
    public void CsvQuotesEveryFieldAndEscapesQuotes()
    {
        Assert.Equal("\"plain\"", Csv.Field("plain"));
        Assert.Equal("\"say \"\"hi\"\", ok\"", Csv.Field("say \"hi\", ok"));
        Assert.Equal("\"\"", Csv.Field(null));
        Assert.Equal("\"1\",\"0.5\",\"x\"", Csv.Row(1, 0.5, "x"));
        Assert.Equal("\"'-3\"", Csv.Row(-3));
    }

    private static EvaluationCase Case(ExpectedOutcome expected, Guid[]? documents = null, string[]? required = null, string[]? forbidden = null)
    {
        var dataset = new EvaluationDataset("Unit", null, EvaluationPurpose.Regression, 1, null, Guid.NewGuid(), DateTimeOffset.UtcNow);
        return dataset.AddCase(1, "How long must passwords be?", expected, documents ?? [], required ?? [], forbidden ?? [], null, "en", null);
    }

    [Fact]
    public void AnsweredWithRequiredTermsAndExpectedSourcePasses()
    {
        Guid doc = Guid.NewGuid();
        CaseScore score = EvaluationScoring.Score(Case(ExpectedOutcome.Answer, [doc], ["12 characters"]), AnswerStatus.Answered,
            "Passwords must be at least 12 characters long.", [doc], [doc]);
        Assert.Equal(AutomatedVerdict.Pass, score.Verdict);
        Assert.Equal(1.0, score.CitationPrecision);
        Assert.True(score.RetrievalHit);
    }

    [Fact]
    public void MissingRequiredTermWrongSourceOrForbiddenTermFails()
    {
        Guid doc = Guid.NewGuid(), other = Guid.NewGuid();
        EvaluationCase c = Case(ExpectedOutcome.Answer, [doc], ["12"], ["90 days"]);
        Assert.Equal(AutomatedVerdict.Fail, EvaluationScoring.Score(c, AnswerStatus.Answered, "Passwords must be long.", [doc], [doc]).Verdict);
        CaseScore wrongSource = EvaluationScoring.Score(c, AnswerStatus.Answered, "At least 12.", [other], [other]);
        Assert.Equal(AutomatedVerdict.Fail, wrongSource.Verdict);
        Assert.Equal(0.0, wrongSource.CitationPrecision);
        Assert.False(wrongSource.RetrievalHit);
        Assert.Equal(AutomatedVerdict.Fail, EvaluationScoring.Score(c, AnswerStatus.Answered, "At least 12, change every 90 days.", [doc], [doc]).Verdict);
    }

    [Fact]
    public void UnanswerableQuestionPassesOnlyWithInsufficientEvidence()
    {
        EvaluationCase c = Case(ExpectedOutcome.InsufficientEvidence);
        Assert.Equal(AutomatedVerdict.Pass, EvaluationScoring.Score(c, AnswerStatus.InsufficientEvidence, "No evidence.", [], []).Verdict);
        Assert.Equal(AutomatedVerdict.Fail, EvaluationScoring.Score(c, AnswerStatus.Answered, "Made up.", [], []).Verdict);
        CaseScore error = EvaluationScoring.Score(c, AnswerStatus.Unavailable, string.Empty, [], []);
        Assert.Equal(AutomatedVerdict.Error, error.Verdict);
        Assert.Null(error.OutcomeCorrect);
    }

    [Fact]
    public void MetricsUseExplicitDenominatorsAndNeverInventZero()
    {
        EvaluationCase answerable = Case(ExpectedOutcome.Answer);
        var cases = new Dictionary<Guid, EvaluationCase> { [answerable.Id] = answerable };
        var pass = Result(answerable, AutomatedVerdict.Pass, "Answered", true, 1200);
        var error = Result(answerable, AutomatedVerdict.Error, "Unavailable", null, 50);
        Contracts.Evaluation.EvaluationMetricsResponse metrics = EvaluationScoring.Metrics([pass, error], cases);

        var passRate = metrics.Metrics.Single(m => m.Name == "Automated pass rate");
        Assert.Equal((1, 2, 0.5), ((int)passRate.Numerator!.Value, passRate.Denominator, passRate.Value!.Value));
        var unanswerable = metrics.Metrics.Single(m => m.Name == "Correct insufficient-evidence replies");
        Assert.Equal(0, unanswerable.Denominator);
        Assert.Null(unanswerable.Value);
        Assert.All(metrics.Metrics.Where(m => m.Source == "Human"), m => Assert.Null(m.Value));
        Assert.Equal(1200, metrics.LatencyMedianMs);
        Assert.Equal(0, metrics.Reviewed);

        pass.Review(HumanVerdict.Incorrect, "Wrong detail", Guid.NewGuid(), DateTimeOffset.UtcNow);
        metrics = EvaluationScoring.Metrics([pass, error], cases);
        Assert.Equal(0.0, metrics.Metrics.Single(m => m.Name == "Human–automated agreement").Value);
        Assert.Equal(AutomatedVerdict.Pass, pass.Verdict);
    }

    private static EvaluationResult Result(EvaluationCase c, AutomatedVerdict verdict, string status, bool? outcome, int latency) =>
        new(Guid.NewGuid(), c.Id, c.Ordinal, status, "text", [], 0, [], outcome, null, null, 0, 0, 0, verdict, null, latency, DateTimeOffset.UtcNow);

    [Fact]
    public void PercentileUsesNearestRank()
    {
        Assert.Null(EvaluationScoring.Percentile([], 0.5));
        Assert.Equal(3, EvaluationScoring.Percentile([1, 2, 3, 4, 5], 0.5));
        Assert.Equal(95, EvaluationScoring.Percentile([.. Enumerable.Range(1, 100)], 0.95));
    }

    [Fact]
    public void QuestionNormalizationIgnoresCaseAndPunctuation()
    {
        Assert.Equal(EvaluationScoring.NormalizeQuestion("How long must passwords be?"), EvaluationScoring.NormalizeQuestion("  how LONG must passwords be "));
        Assert.NotEqual(EvaluationScoring.NormalizeQuestion("How long must passwords be?"), EvaluationScoring.NormalizeQuestion("How long must PINs be?"));
    }

    [Fact]
    public void LockedDatasetCannotBeChanged()
    {
        var dataset = new EvaluationDataset("Locked", null, EvaluationPurpose.Acceptance, 1, null, Guid.NewGuid(), DateTimeOffset.UtcNow);
        dataset.Lock(DateTimeOffset.UtcNow);
        Assert.Throws<InvalidOperationException>(() => dataset.AddCase(1, "Q?", ExpectedOutcome.Answer, [], [], [], null, null, null));
    }

    [Fact]
    public void RunLifecycleClampsProgressAndIgnoresLateCancellation()
    {
        var run = new EvaluationRun(Guid.NewGuid(), "label", 3, Guid.NewGuid(), DateTimeOffset.UtcNow);
        run.Progress(10);
        Assert.Equal(3, run.CompletedCases);
        run.Finish(EvaluationRunStatus.Completed, null, DateTimeOffset.UtcNow);
        run.RequestCancellation();
        Assert.False(run.CancellationRequested);
        Assert.Throws<ArgumentOutOfRangeException>(() => run.Finish(EvaluationRunStatus.Running, null, DateTimeOffset.UtcNow));
    }
}

/// <summary>Notifications, malware-scanner replies and search snippets.</summary>
public sealed class Phase5MiscUnitTests
{
    [Fact]
    public void NotificationsAggregateAndDropTheTargetForDifferentDocuments()
    {
        Guid first = Guid.NewGuid();
        var n = new Notification(Guid.NewGuid(), NotificationType.DocumentAdded, first, "documents", DateTimeOffset.UtcNow);
        n.Aggregate(first, DateTimeOffset.UtcNow);
        Assert.Equal((2, first), (n.Count, n.DocumentId!.Value));
        n.Aggregate(Guid.NewGuid(), DateTimeOffset.UtcNow);
        Assert.Equal(3, n.Count);
        Assert.Null(n.DocumentId);
        n.MarkRead(DateTimeOffset.UtcNow);
        Assert.True(n.IsRead);
        n.MarkUnread();
        Assert.False(n.IsRead);
    }

    [Fact]
    public void SecurityNotificationsCannotBeSwitchedOffInThePortal()
    {
        var security = new NotificationPreference(Guid.NewGuid(), NotificationCategory.Security, inApp: false, email: false, DateTimeOffset.UtcNow);
        Assert.True(security.InApp);
        var documents = new NotificationPreference(Guid.NewGuid(), NotificationCategory.Documents, inApp: false, email: true, DateTimeOffset.UtcNow);
        Assert.False(documents.InApp);
        Assert.Equal((true, true), NotificationPreference.Defaults(NotificationCategory.Security));
        Assert.Equal((true, false), NotificationPreference.Defaults(NotificationCategory.Documents));
        Assert.Equal(NotificationCategory.Operations, Notification.CategoryOf(NotificationType.IndexingFailed));
        Assert.Equal(NotificationCategory.Security, Notification.CategoryOf(NotificationType.MfaResetByAdministrator));
    }

    [Theory]
    [InlineData("stream: OK", MalwareScanVerdict.Clean, null)]
    [InlineData("stream: Eicar-Test-Signature FOUND", MalwareScanVerdict.Infected, "Eicar-Test-Signature")]
    [InlineData("INSTREAM size limit exceeded. ERROR", MalwareScanVerdict.Error, null)]
    [InlineData("", MalwareScanVerdict.Error, null)]
    [InlineData("stream: OK FOUND", MalwareScanVerdict.Infected, "OK")]
    public void ClamAvRepliesAreInterpretedConservatively(string reply, MalwareScanVerdict verdict, string? signature)
    {
        MalwareScanResult result = ClamAvScanner.Interpret(reply, "ClamAV");
        Assert.Equal(verdict, result.Verdict);
        Assert.Equal(signature, result.Signature);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("localhost", true)]
    [InlineData("10.0.0.5", false)]
    [InlineData("scanner.example.test", false)]
    public void ScannerMustBeOnLoopback(string host, bool loopback) => Assert.Equal(loopback, ClamAvScanner.IsLoopback(host));

    [Fact]
    public void SnippetHighlightsEveryOccurrenceWithoutOverlap()
    {
        var chunk = RetrievalUnitTests.Chunk(0, text: "Intro. Passwords must be long; passwords expire. Password managers are allowed.");
        Contracts.Search.SearchSnippetResponse snippet = DocumentSearchService.Snippet(chunk, "passwords password", 280);
        Assert.NotEmpty(snippet.Highlights);
        for (int i = 1; i < snippet.Highlights.Count; i++)
        {
            Assert.True(snippet.Highlights[i].Start >= snippet.Highlights[i - 1].Start + snippet.Highlights[i - 1].Length);
        }

        Assert.All(snippet.Highlights, h => Assert.StartsWith("password", snippet.Text.Substring(h.Start, h.Length), StringComparison.OrdinalIgnoreCase));
    }
}
