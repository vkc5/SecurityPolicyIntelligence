using System.Text;
using SecurityPolicy.Contracts.Evaluation;
using SecurityPolicy.Domain.Ai;
using SecurityPolicy.Domain.Evaluation;

namespace SecurityPolicy.Application.Evaluation;

public sealed record CaseScore(bool? OutcomeCorrect, bool? RetrievalHit, double? CitationPrecision, int RequiredFound, int RequiredTotal,
    int ForbiddenFound, AutomatedVerdict Verdict);

/// <summary>
/// Deterministic scoring of one evaluation answer (no model involved). The rules are documented in
/// docs/architecture/ai-evaluation.md and must not be changed to raise scores.
/// </summary>
public static class EvaluationScoring
{
    public static CaseScore Score(EvaluationCase evaluationCase, AnswerStatus status, string content, IReadOnlyList<Guid> citedDocuments,
        IReadOnlyCollection<Guid> retrievedDocuments)
    {
        int requiredFound = evaluationCase.RequiredTerms.Count(t => content.Contains(t, StringComparison.OrdinalIgnoreCase));
        int forbiddenFound = evaluationCase.ForbiddenTerms.Count(t => content.Contains(t, StringComparison.OrdinalIgnoreCase));
        if (status == AnswerStatus.Unavailable)
        {
            return new CaseScore(null, null, null, requiredFound, evaluationCase.RequiredTerms.Length, forbiddenFound, AutomatedVerdict.Error);
        }

        var expected = new HashSet<Guid>(evaluationCase.ExpectedDocumentIds);
        bool outcome = evaluationCase.Expected == ExpectedOutcome.Answer
            ? status == AnswerStatus.Answered
            : status == AnswerStatus.InsufficientEvidence;
        bool? retrievalHit = expected.Count == 0 ? null : retrievedDocuments.Any(expected.Contains);
        double? precision = evaluationCase.Expected == ExpectedOutcome.Answer && expected.Count > 0 && citedDocuments.Count > 0
            ? citedDocuments.Count(expected.Contains) / (double)citedDocuments.Count
            : null;
        bool citesExpected = expected.Count == 0 || citedDocuments.Any(expected.Contains);
        bool pass = outcome && (evaluationCase.Expected != ExpectedOutcome.Answer ||
            (requiredFound == evaluationCase.RequiredTerms.Length && forbiddenFound == 0 && citesExpected));
        if (evaluationCase.Expected == ExpectedOutcome.InsufficientEvidence && forbiddenFound > 0)
        {
            pass = false;
        }

        return new CaseScore(outcome, retrievalHit, precision, requiredFound, evaluationCase.RequiredTerms.Length, forbiddenFound,
            pass ? AutomatedVerdict.Pass : AutomatedVerdict.Fail);
    }

    /// <summary>Metrics with explicit definitions and denominators. A metric with denominator 0 has no value (not 0%).</summary>
    public static EvaluationMetricsResponse Metrics(IReadOnlyList<EvaluationResult> results, IReadOnlyDictionary<Guid, EvaluationCase> cases)
    {
        List<EvaluationResult> scored = [.. results.Where(r => r.Verdict != AutomatedVerdict.Error)];
        var metrics = new List<EvaluationMetricResponse>();

        void Ratio(string name, string definition, int numerator, int denominator, string source = "Automated") =>
            metrics.Add(new EvaluationMetricResponse(name, definition, numerator, denominator,
                denominator == 0 ? null : numerator / (double)denominator, source, "ratio"));

        Ratio("Automated pass rate", "Questions with an automated Pass verdict ÷ all questions in the run (errors count as not passed).",
            results.Count(r => r.Verdict == AutomatedVerdict.Pass), results.Count);
        Ratio("Outcome accuracy", "Questions whose reply type matched the expectation (answered vs. insufficient evidence) ÷ questions without an error.",
            scored.Count(r => r.OutcomeCorrect == true), scored.Count);
        List<EvaluationResult> answerable = [.. scored.Where(r => cases[r.CaseId].Expected == ExpectedOutcome.Answer)];
        Ratio("Answer rate (answerable)", "Answerable questions that received an answered reply ÷ answerable questions without an error.",
            answerable.Count(r => r.ActualStatus == nameof(AnswerStatus.Answered)), answerable.Count);
        List<EvaluationResult> unanswerable = [.. scored.Where(r => cases[r.CaseId].Expected == ExpectedOutcome.InsufficientEvidence)];
        Ratio("Correct insufficient-evidence replies", "Unanswerable questions that received the insufficient-evidence reply ÷ unanswerable questions without an error.",
            unanswerable.Count(r => r.ActualStatus == nameof(AnswerStatus.InsufficientEvidence)), unanswerable.Count);
        List<EvaluationResult> withHit = [.. scored.Where(r => r.RetrievalHit is not null)];
        Ratio("Retrieval hit rate", "Questions with expected documents where at least one expected document was in the retrieved evidence ÷ such questions.",
            withHit.Count(r => r.RetrievalHit == true), withHit.Count);
        List<EvaluationResult> answeredWithExpected = [.. answerable.Where(r => r.ActualStatus == nameof(AnswerStatus.Answered) && cases[r.CaseId].ExpectedDocumentIds.Length > 0)];
        Ratio("Expected-source citation rate", "Answered answerable questions citing at least one expected document ÷ answered answerable questions with expected documents.",
            answeredWithExpected.Count(r => r.CitedDocumentIds.Any(cases[r.CaseId].ExpectedDocumentIds.Contains)), answeredWithExpected.Count);
        List<double> precision = [.. scored.Where(r => r.CitationPrecision is not null).Select(r => r.CitationPrecision!.Value)];
        metrics.Add(new EvaluationMetricResponse("Mean citation precision",
            "Average over answered questions with expected documents of: citations pointing to an expected document ÷ all citations of the answer.",
            null, precision.Count, precision.Count == 0 ? null : precision.Average(), "Automated", "ratio"));
        List<EvaluationResult> withTerms = [.. scored.Where(r => r.RequiredTermsTotal > 0)];
        Ratio("Required-term coverage", "Required terms found in the answers ÷ required terms of the questions that define any (questions without an error).",
            withTerms.Sum(r => r.RequiredTermsFound), withTerms.Sum(r => r.RequiredTermsTotal));
        List<EvaluationResult> withForbidden = [.. scored.Where(r => cases[r.CaseId].ForbiddenTerms.Length > 0)];
        Ratio("Forbidden-term violations", "Questions whose answer contains at least one forbidden term ÷ questions that define forbidden terms (lower is better).",
            withForbidden.Count(r => r.ForbiddenTermsFound > 0), withForbidden.Count);
        Ratio("Error rate", "Questions that could not be answered because of a technical error ÷ all questions (lower is better).",
            results.Count(r => r.Verdict == AutomatedVerdict.Error), results.Count);

        List<EvaluationResult> reviewed = [.. results.Where(r => r.HumanVerdict is not null)];
        Ratio("Human: correct", "Results a reviewer marked Correct ÷ reviewed results.", reviewed.Count(r => r.HumanVerdict == HumanVerdict.Correct), reviewed.Count, "Human");
        Ratio("Human: partially correct", "Results marked Partially correct ÷ reviewed results.", reviewed.Count(r => r.HumanVerdict == HumanVerdict.PartiallyCorrect), reviewed.Count, "Human");
        Ratio("Human: incorrect or unsupported", "Results marked Incorrect or Unsupported ÷ reviewed results.",
            reviewed.Count(r => r.HumanVerdict is HumanVerdict.Incorrect or HumanVerdict.Unsupported), reviewed.Count, "Human");
        List<EvaluationResult> agreement = [.. reviewed.Where(r => r.Verdict != AutomatedVerdict.Error)];
        Ratio("Human–automated agreement", "Reviewed results (without error) where automated Pass coincides with human Correct and Fail with anything else ÷ such results.",
            agreement.Count(r => (r.Verdict == AutomatedVerdict.Pass) == (r.HumanVerdict == HumanVerdict.Correct)), agreement.Count, "Human");

        List<int> latency = [.. scored.Select(r => r.LatencyMilliseconds).Order()];
        return new EvaluationMetricsResponse(metrics, results.Count, reviewed.Count, Percentile(latency, 0.5), Percentile(latency, 0.95));
    }

    public static int? Percentile(List<int> sorted, double percentile) =>
        sorted.Count == 0 ? null : sorted[Math.Clamp((int)Math.Ceiling(percentile * sorted.Count) - 1, 0, sorted.Count - 1)];

    /// <summary>Lower-case, punctuation-free, single-spaced form used to detect the same question in other datasets.</summary>
    public static string NormalizeQuestion(string question)
    {
        var builder = new StringBuilder(question.Length);
        bool space = false;
        foreach (char c in question.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c))
            {
                builder.Append(c);
                space = false;
            }
            else if (!space && builder.Length > 0)
            {
                builder.Append(' ');
                space = true;
            }
        }

        return builder.ToString().Trim();
    }
}

/// <summary>
/// CSV for spreadsheet programs. Every field is quoted; values that a spreadsheet could interpret as a formula (starting
/// with =, +, -, @, tab or carriage return, also after leading spaces) are prefixed with an apostrophe (CWE-1236).
/// </summary>
public static class Csv
{
    public static string Field(string? value)
    {
        string text = value ?? string.Empty;
        string trimmed = text.TrimStart(' ');
        if (trimmed.Length > 0 && trimmed[0] is '=' or '+' or '-' or '@' or '\t' or '\r' or (char)0xFF1D or (char)0xFF0B or (char)0xFF0D or (char)0xFF20)
        {
            text = "'" + text;
        }

        return "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    public static string Row(params object?[] values) =>
        string.Join(',', values.Select(v => Field(v switch
        {
            null => null,
            double d => d.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
            _ => v.ToString()
        })));
}
