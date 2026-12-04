using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SecurityPolicy.Application.Retrieval;
using SecurityPolicy.Domain.Ai;

namespace SecurityPolicy.Application.Assistant;

/// <param name="Kind">paragraph | heading | bullet | numbered | table (see AnswerPartKinds).</param>
public sealed record ValidatedPart(string Text, IReadOnlyList<string> Citations, bool SupportVerified, string Kind = "paragraph");

/// <param name="Problems">Reasons the response was rejected (used for one bounded correction attempt).</param>
public sealed record AnswerValidation(
    bool IsValid,
    AnswerStatus Status,
    IReadOnlyList<ValidatedPart> Parts,
    string? Clarification,
    string? MissingInformation,
    IReadOnlyList<string> Problems)
{
    /// <summary>Validated, user-facing explanation for an insufficient-evidence answer (null when unsafe or absent).</summary>
    public string? Explanation { get; init; }
}

/// <summary>
/// Server-side validation of the model's structured answer. The model output is untrusted: it is parsed strictly,
/// every citation must be one of the evidence labels given to the model, material statements must be cited, and a
/// deterministic support check compares each cited statement with the cited text (numbers and identifiers must appear
/// verbatim; for same-language text, enough content words must overlap). Structural validity and claim support are
/// reported separately; this check is a safeguard, not proof of semantic entailment.
/// </summary>
public static partial class AnswerValidator
{
    public const int MaximumParts = 24;
    public const int MaximumPartLength = 1500;
    public const double MinimumOverlap = 0.34;

    public static AnswerValidation Validate(string? json, IReadOnlyList<EvidenceItem> evidence, string? question = null)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return Invalid("The response was empty.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
        }
        catch (JsonException)
        {
            return Invalid("The response was not valid JSON.");
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Invalid("The response must be a JSON object.");
            }

            string? statusText = root.TryGetProperty("status", out JsonElement s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            AnswerStatus? status = statusText switch
            {
                AnswerPrompt.StatusAnswered => AnswerStatus.Answered,
                AnswerPrompt.StatusInsufficient => AnswerStatus.InsufficientEvidence,
                AnswerPrompt.StatusClarification => AnswerStatus.ClarificationNeeded,
                AnswerPrompt.StatusConflict => AnswerStatus.Conflict,
                _ => null
            };
            if (status is null)
            {
                return Invalid("\"status\" must be one of answered, insufficient_evidence, clarification_needed, conflict.");
            }

            // "message" (prompt v3) carries the clarification question or the insufficient-evidence explanation;
            // "clarification_question" is the v2 name and is still accepted.
            string? message = OptionalString(root, "message");
            string? clarification = OptionalString(root, "clarification_question") ?? (status == AnswerStatus.ClarificationNeeded ? message : null);
            string? missing = OptionalString(root, "missing_information");
            string? explanation = status == AnswerStatus.InsufficientEvidence ? SafeMessage(message, evidence, question) : null;
            clarification = SafeMessage(clarification, evidence, question);
            Dictionary<string, EvidenceItem> byLabel = evidence.ToDictionary(e => e.Label, StringComparer.OrdinalIgnoreCase);
            var parts = new List<ValidatedPart>();
            if (root.TryGetProperty("parts", out JsonElement partsElement))
            {
                if (partsElement.ValueKind != JsonValueKind.Array)
                {
                    return Invalid("\"parts\" must be an array.");
                }

                int index = 0;
                foreach (JsonElement part in partsElement.EnumerateArray())
                {
                    index++;
                    if (index > MaximumParts)
                    {
                        problems.Add($"The answer has more than {MaximumParts} parts.");
                        break;
                    }

                    string text = Clean(part.ValueKind == JsonValueKind.Object && part.TryGetProperty("text", out JsonElement t) &&
                        t.ValueKind == JsonValueKind.String ? t.GetString() : null);
                    string kind = PartKind(part);
                    text = Clean(StripListMarker(text, kind));
                    if (text.Length == 0)
                    {
                        continue;
                    }

                    if (text.Length > MaximumPartLength)
                    {
                        problems.Add($"Part {index} is too long.");
                        continue;
                    }

                    var labels = new List<string>();
                    if (part.TryGetProperty("citations", out JsonElement citations) && citations.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement c in citations.EnumerateArray())
                        {
                            string label = NormalizeLabel(c.ValueKind == JsonValueKind.String ? c.GetString() : null);
                            if (label.Length == 0)
                            {
                                continue;
                            }

                            if (!byLabel.TryGetValue(label, out EvidenceItem? item))
                            {
                                problems.Add($"Part {index} cites \"{Truncate(label, 12)}\", which is not an evidence id.");
                                continue;
                            }

                            if (!labels.Contains(item.Label))
                            {
                                labels.Add(item.Label);
                            }
                        }
                    }

                    // Inline markers such as "[S2]" in the text are removed; citations come only from the citations array.
                    text = Clean(InlineMarker().Replace(text, string.Empty));
                    string plain = Plain(text);
                    if (kind == "heading")
                    {
                        // Headings organize the answer; they carry no claims of their own (values must come from cited parts).
                        if (plain.Length > 120 || Number().Matches(Fold(plain)).Any(n => !evidence.Any(e => Fold(e.Chunk.Text).Contains(n.Value, StringComparison.Ordinal))))
                        {
                            problems.Add($"Part {index} is a heading with a value or too much text; put statements in cited paragraphs.");
                            continue;
                        }

                        parts.Add(new ValidatedPart(text, [], false, kind));
                        continue;
                    }

                    if (labels.Count == 0)
                    {
                        if (IsMaterial(plain))
                        {
                            problems.Add($"Part {index} states a requirement or value without citing evidence.");
                        }

                        parts.Add(new ValidatedPart(text, [], false, kind));
                        continue;
                    }

                    (bool supported, bool verified, string? reason) = CheckSupport(plain, labels.Select(l => byLabel[l]).ToList());
                    if (!supported)
                    {
                        problems.Add($"Part {index} is not supported by the cited evidence ({reason}).");
                    }

                    parts.Add(new ValidatedPart(text, labels, verified, kind));
                }
            }

            switch (status)
            {
                case AnswerStatus.Answered or AnswerStatus.Conflict when !parts.Any(p => p.Citations.Count > 0):
                    problems.Add("An answer must cite at least one evidence id.");
                    break;
                case AnswerStatus.ClarificationNeeded when string.IsNullOrWhiteSpace(clarification) && parts.All(p => p.Kind == "heading"):
                    problems.Add("A clarification request must contain the question to ask.");
                    break;
            }

            return new AnswerValidation(problems.Count == 0, status.Value, parts, clarification, missing, problems) { Explanation = explanation };
        }

        static AnswerValidation Invalid(string problem) =>
            new(false, AnswerStatus.Unavailable, [], null, null, [problem]);
    }

    /// <summary>
    /// Deterministic support check. Fails when a number or identifier in the statement is absent from the cited text
    /// (catches altered values and invented controls). The content-word overlap check runs only when statement and
    /// evidence share a script (cross-language answers are checked for numbers and identifiers only).
    /// </summary>
    public static (bool Supported, bool Verified, string? Reason) CheckSupport(string statement, IReadOnlyList<EvidenceItem> cited)
    {
        string evidenceText = Fold(string.Join("\n", cited.Select(c => c.Chunk.Text + "\n" + string.Join(" ", c.Chunk.HeadingPath) + "\n" + c.Scope.Title +
            "\n" + c.Scope.DeclaredIdentifier + "\n" + c.Scope.DeclaredVersion)));
        string folded = Fold(statement);

        // The publication identifier of a cited document ("SP 800-53", "RFC 9325") names the source; its numbers are not
        // requirement values. Only those mentions are set aside: every other number must still appear in the cited text.
        string withoutPublications = PublicationIdentifiers.RemoveMentions(statement, cited.Select(c => c.Scope));
        foreach (Match number in Number().Matches(Fold(withoutPublications)))
        {
            if (!evidenceText.Contains(number.Value, StringComparison.Ordinal) && !NumberWordPresent(number.Value, evidenceText))
            {
                return (false, false, $"the value {number.Value} does not appear in the cited text");
            }
        }

        string rawEvidence = string.Join("\n", cited.Select(c => string.Join("\n", c.Chunk.HeadingPath) + "\n" + c.Chunk.Text));
        foreach (QueryIdentifier identifier in QueryAnalyzer.Analyze(withoutPublications).Identifiers.Where(i => i.Kind != IdentifierKind.Section))
        {
            // An enhancement such as AC-2(3) is defined as "(3) …" inside the AC-2 section, without the literal "AC-2(3)".
            bool definedStructurally = identifier.Kind == IdentifierKind.ControlEnhancement &&
                identifier.StructuralTextPattern is { } item && identifier.ParentHeadingPattern is { } parent &&
                Regex.IsMatch(rawEvidence, item) &&
                cited.Any(c => c.Chunk.HeadingPath.Any(h => Regex.IsMatch(h, parent)));
            if (!definedStructurally &&
                !evidenceText.Contains(identifier.Display, StringComparison.OrdinalIgnoreCase) &&
                !evidenceText.Contains(identifier.Display.Replace("(", " (", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase))
            {
                return (false, false, $"{identifier.Display} does not appear in the cited text");
            }
        }

        bool statementArabic = QueryAnalyzer.IsArabic(folded);
        bool evidenceArabic = QueryAnalyzer.IsArabic(evidenceText);
        if (statementArabic != evidenceArabic)
        {
            return (true, false, null);
        }

        List<string> words = ContentWords(folded, statementArabic);
        if (words.Count < 3)
        {
            return (true, words.Count > 0 && words.All(w => evidenceText.Contains(w, StringComparison.Ordinal)), null);
        }

        int found = words.Count(w => evidenceText.Contains(w, StringComparison.Ordinal));
        double overlap = found / (double)words.Count;
        return overlap >= MinimumOverlap
            ? (true, true, null)
            : (false, false, string.Create(CultureInfo.InvariantCulture, $"only {found} of {words.Count} key terms appear in the cited text"));
    }

    /// <summary>The part type from the model (unknown or missing → paragraph).</summary>
    public static string PartKind(JsonElement part) =>
        part.ValueKind == JsonValueKind.Object && part.TryGetProperty("type", out JsonElement k) && k.ValueKind == JsonValueKind.String &&
        k.GetString() is "heading" or "bullet" or "numbered" or "table" ? k.GetString()! : "paragraph";

    /// <summary>Removes a list marker the model may repeat inside a bullet/numbered item ("- ", "• ", "2. ").</summary>
    public static string StripListMarker(string text, string kind) =>
        kind is "bullet" or "numbered" ? ListMarker().Replace(text, string.Empty) : kind == "heading" ? text.TrimStart('#', ' ').TrimEnd(':') : text;

    /// <summary>Text without formatting markers (**bold**, table separators), used for every check.</summary>
    public static string Plain(string text) => Emphasis().Replace(text, string.Empty).Replace(" | ", "; ", StringComparison.Ordinal);

    /// <summary>
    /// A model-written explanation or clarification question is shown only when it carries no evidence ids and every
    /// number in it appears in the evidence or in the user's question (it must not introduce values).
    /// </summary>
    public static string? SafeMessage(string? message, IReadOnlyList<EvidenceItem> evidence, string? question)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        string text = Clean(InlineMarker().Replace(Plain(message), string.Empty));
        if (text.Length == 0 || text.Length > 600 || LabelMention().IsMatch(text))
        {
            return null;
        }

        string allowed = Fold(string.Join("\n", evidence.Select(e => e.Chunk.Text + "\n" + e.Scope.Title)) + "\n" + (question ?? string.Empty));
        return Number().Matches(Fold(text)).All(n => allowed.Contains(n.Value, StringComparison.Ordinal)) ? text : null;
    }

    /// <summary>Statements that need a citation: values, obligations, roles, deadlines (not short connective text).</summary>
    public static bool IsMaterial(string text) =>
        text.Length > 200 || Number().IsMatch(Fold(text)) || Obligation().IsMatch(text);

    public static string NormalizeLabel(string? value)
    {
        string label = (value ?? string.Empty).Trim().Trim('[', ']', '(', ')', ' ').ToUpperInvariant();
        return LabelPattern().IsMatch(label) ? label : string.Empty;
    }

    /// <summary>Removes control characters and markup-like angle brackets the plain-text answer never needs.</summary>
    public static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (c is '\n' or '\t' || !char.IsControl(c))
            {
                builder.Append(c);
            }
        }

        return builder.ToString().Trim();
    }

    /// <summary>Case, digits and Arabic letter variants folded for comparison only.</summary>
    public static string Fold(string text)
    {
        string normalized = QueryAnalyzer.Normalize(text).ToLowerInvariant();
        var builder = new StringBuilder(normalized.Length);
        foreach (char c in normalized)
        {
            // Arabic diacritics (harakat, tatweel) removed; alef/ya/ta marbuta variants unified.
            if (c is >= (char)0x064B and <= (char)0x065F or (char)0x0670 or (char)0x0640)
            {
                continue;
            }

            builder.Append(c switch
            {
                (char)0x0622 or (char)0x0623 or (char)0x0625 => (char)0x0627,
                (char)0x0649 => (char)0x064A,
                (char)0x0629 => (char)0x0647,
                _ => c
            });
        }

        return builder.ToString();
    }

    private static List<string> ContentWords(string folded, bool arabic)
    {
        var words = new List<string>();
        foreach (Match m in Word().Matches(folded))
        {
            string w = m.Value;
            if (w.Length < (arabic ? 3 : 4) || StopWords.Contains(w) || w.All(char.IsDigit))
            {
                continue;
            }

            // Prefix matching tolerates inflection (requirement/required, passwords/password).
            string stem = arabic ? w : w.Length > 6 ? w[..6] : w;
            if (!words.Contains(stem))
            {
                words.Add(stem);
            }
        }

        return words;
    }

    private static bool NumberWordPresent(string number, string evidence) =>
        number switch
        {
            "1" => evidence.Contains("one", StringComparison.Ordinal) || evidence.Contains("once", StringComparison.Ordinal),
            "2" => evidence.Contains("two", StringComparison.Ordinal) || evidence.Contains("twice", StringComparison.Ordinal),
            "3" => evidence.Contains("three", StringComparison.Ordinal),
            "4" => evidence.Contains("four", StringComparison.Ordinal),
            "5" => evidence.Contains("five", StringComparison.Ordinal),
            "6" => evidence.Contains("six", StringComparison.Ordinal),
            "7" => evidence.Contains("seven", StringComparison.Ordinal),
            "10" => evidence.Contains("ten", StringComparison.Ordinal),
            "12" => evidence.Contains("twelve", StringComparison.Ordinal),
            _ => false
        };

    private static string? OptionalString(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement e) && e.ValueKind == JsonValueKind.String && Clean(e.GetString()) is { Length: > 0 } v
            ? Truncate(v, 1000)
            : null;

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "this", "that", "with", "from", "have", "been", "were", "they", "their", "there", "which", "what", "when", "where", "will",
        "shall", "must", "should", "would", "could", "also", "into", "only", "such", "than", "then", "them", "these", "those", "each",
        "other", "about", "under", "within", "without", "according", "document", "documents", "policy", "evidence", "states", "stated",
        "says", "require", "requires", "required", "following", "includes", "include", "including", "organization", "organizations",
        "الذي", "التي", "هذه", "هذا", "ذلك", "على", "إلى", "الى", "من", "في", "عن", "مع", "يجب", "وفق", "حسب", "السياسه", "الوثيقه"
    };

    [GeneratedRegex(@"\d+(?:[.,]\d+)*", RegexOptions.CultureInvariant)]
    private static partial Regex Number();

    [GeneratedRegex(@"[\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    /// <summary>
    /// Evidence labels written into the text: bracketed ("[S1]", "(S1)", "(S3, S4)") or ranges ("S1–S8"). Citations come
    /// only from the citations array. A bare "S3" is left alone (it could be legitimate text such as a product name).
    /// </summary>
    [GeneratedRegex(@"\s*[\[(]\s*S\d{1,3}(?:\s*(?:,|and|-|–)\s*S\d{1,3})*\s*[\])]|(?<![\p{L}\p{N}])S\d{1,3}\s*(?:-|–)\s*S\d{1,3}(?![\p{L}\p{N}])", RegexOptions.CultureInvariant)]
    private static partial Regex InlineMarker();

    [GeneratedRegex(@"^S\d{1,3}$", RegexOptions.CultureInvariant)]
    private static partial Regex LabelPattern();

    [GeneratedRegex(@"(?<![\p{L}\p{N}])S\d{1,3}(?![\p{L}\p{N}])", RegexOptions.CultureInvariant)]
    private static partial Regex LabelMention();

    [GeneratedRegex(@"^\s*(?:[-*•·]|\d{1,2}[.)])\s+", RegexOptions.CultureInvariant)]
    private static partial Regex ListMarker();

    [GeneratedRegex(@"\*\*|__", RegexOptions.CultureInvariant)]
    private static partial Regex Emphasis();

    [GeneratedRegex(@"\b(must|shall|required|mandatory|prohibited|forbidden|not permitted|may not|should|recommended|responsible|deadline|within|every|days|hours|months|annually|quarterly)\b|يجب|يُمنع|يمنع|إلزامي|مطلوب|يحظر", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Obligation();
}
