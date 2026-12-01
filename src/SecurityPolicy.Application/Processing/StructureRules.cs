using System.Text.RegularExpressions;

namespace SecurityPolicy.Application.Processing;

/// <summary>
/// Conservative text patterns used to interpret document structure (English and Arabic). Each rule only changes
/// how text is classified or grouped; no rule removes or rewrites text.
/// </summary>
public static partial class StructureRules
{
    private const int MaximumEndMarkerLength = 80;

    /// <summary>
    /// A closing marker such as "End of Policy", "End of Policy — POL-SEC-001", "*** END OF DOCUMENT ***",
    /// "End of Standard (v2.1)" or "نهاية السياسة". It is kept as text but never becomes a section heading. A trailing
    /// reference is accepted only when it contains a digit (an identifier or version), so headings such as
    /// "End of Policy Review" or "End-user devices" are not markers.
    /// </summary>
    public static bool IsEndMarker(string text)
    {
        string trimmed = text.Trim();
        if (trimmed.Length > MaximumEndMarkerLength)
        {
            return false;
        }

        Match match = EndMarker().Match(trimmed);
        return match.Success && (!match.Groups["ref"].Success || match.Groups["ref"].Value.Any(char.IsDigit));
    }

    /// <summary>Text phrased as a requirement ("must", "shall", "يجب"). Such bold lines are emphasised rules, not headings.</summary>
    public static bool ReadsAsRequirement(string text) => Requirement().IsMatch(text);

    /// <summary>
    /// A sentence or paragraph that qualifies the text before it ("Exception: …", "However, …", "unless …"). Chunk
    /// boundaries are not placed right before it, so conditions and exceptions stay with their requirement.
    /// </summary>
    public static bool IsQualifier(ReadOnlySpan<char> text) => Qualifier().IsMatch(text);

    /// <summary>A sentence that introduces what follows ("… the following requirements:"), kept with its first item.</summary>
    public static bool IsIntroduction(string text) => text.TrimEnd().EndsWith(':');

    /// <summary>
    /// A table-of-contents entry after normalization ("2.1 REQUIREMENTS AND CONTROLS … 7"). Not removed — headings
    /// listed in a contents page are real text — but Phase 4 can down-rank chunks made mostly of such lines.
    /// </summary>
    public static bool IsTableOfContentsEntry(string line) => TocEntry().IsMatch(line.Trim());

    /// <summary>Share (0–1) of the non-empty lines of <paramref name="text"/> that are table-of-contents entries.</summary>
    public static double TableOfContentsShare(string text)
    {
        string[] lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length == 0 ? 0 : lines.Count(IsTableOfContentsEntry) / (double)lines.Length;
    }

    /// <summary>Whether a line starts like a metadata field ("Policy ID: …", "Effective date: …").</summary>
    public static bool StartsWithLabel(string line) => LabelStart().IsMatch(line.TrimStart());

    /// <summary>
    /// Policy/document identifier declared on a metadata line: "Policy ID: POL-SEC-002", "Document Number: DOC-7",
    /// "Reference No.: R-12", "رقم السياسة: FIC-1". Several fields may share the line ("Policy ID: POL-1 Version: 1.0").
    /// Only lines that start with a "Label:" are considered, the label needs a colon (or #), and the value must be one
    /// token containing a digit — so identifiers are never taken from ordinary sentences.
    /// </summary>
    public static string? DeclaredIdentifier(string line)
    {
        string trimmed = line.Trim();
        if (!StartsWithLabel(trimmed))
        {
            return null;
        }

        foreach (Match match in Identifier().Matches(trimmed))
        {
            if (match.Groups["v"].Value.Any(char.IsDigit))
            {
                return match.Groups["v"].Value;
            }
        }

        return null;
    }

    /// <summary>
    /// Version declared on a metadata line: "Version: 2.0", "Revision: 3", "Rev.: 4", "Ver. 1.1", "الإصدار: 1.2", also
    /// after another field on the same line ("Policy ID: POL-1 Version: 1.0"). A line consisting only of "Version 2.1"
    /// or "Rev. 3" (no colon) is accepted too; versions inside sentences are not.
    /// </summary>
    public static string? DeclaredVersion(string line)
    {
        string trimmed = line.Trim();
        Match whole = VersionLine().Match(trimmed);
        if (whole.Success)
        {
            return whole.Groups["v"].Value;
        }

        if (!StartsWithLabel(trimmed))
        {
            return null;
        }

        Match field = VersionField().Match(trimmed);
        return field.Success ? field.Groups["v"].Value : null;
    }

    [GeneratedRegex(@"^[\s\-–—―*=_~#.•]*(?:end\s+of\s+(?:the\s+)?(?:policy|document|procedure|standard|guideline|section|text|file)|end|(?:نهاية|انتهى|انتهت)\s+(?:السياسة|الوثيقة|المستند|الإجراء|المعيار))(?:\s*[-–—―:|/,(\[]?\s*(?<ref>[\p{L}\p{Nd}][\p{L}\p{Nd}._/\-]{0,40}(?:\s+v?\d+(?:\.\d+){0,3})?)[)\]]?)?[\s\-–—―*=_~#.•]*$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex EndMarker();

    [GeneratedRegex(@"\b(?:must|shall|should|required|cannot|prohibited)\b|(?:^|\s)(?:يجب|ينبغي|يمنع|يحظر|لا يجوز)(?:\s|$)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Requirement();

    [GeneratedRegex(@"^\W*(?:however|except|exceptions?|unless|provided\s+that|notwithstanding|this\s+(?:does\s+not|shall\s+not)\s+apply|note|otherwise|in\s+this\s+case|باستثناء|استثناء|إلا|ما\s+لم|ومع\s+ذلك|ملاحظة|بشرط)\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Qualifier();

    // Text, an ellipsis (normalized dot leader), then a page number (arabic or roman), possibly followed by more entries.
    [GeneratedRegex(@"^\S.{0,200}?\s…\s(?:\d{1,4}|[ivxlcdm]{1,7})(?:\s|$)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex TocEntry();

    // A short label (one to four words) followed by a colon or # at the start of the line.
    [GeneratedRegex(@"^[\p{L}][\p{L}\p{M}.&'()/-]{0,25}(?:\s+[\p{L}\p{M}.&'()/-]{1,25}){0,3}\s*[:#]\s*\S", RegexOptions.CultureInvariant)]
    private static partial Regex LabelStart();

    [GeneratedRegex(@"(?:^|(?<=[\s|;,(]))(?:(?:policy|document|doc\.?|standard|procedure|guideline)\s*(?:id|identifier|code|number|no\.?|ref(?:erence)?\.?(?:\s*(?:no\.?|number))?)|reference\s*(?:id|number|no\.?)?|ref\.?\s*(?:no\.?)?|(?:رقم|معرف)\s+(?:السياسة|الوثيقة|المستند)|الرقم\s+المرجعي)\s*[:#]\s*(?<v>[\p{L}\p{Nd}][\p{L}\p{Nd}._/\-]{0,48}[\p{L}\p{Nd}])(?=$|[\s,;|)])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Identifier();

    [GeneratedRegex(@"(?:^|(?<=[\s|;,(]))(?:(?:document|policy)\s+)?(?:version|ver\.|revision|rev\.?|الإصدار|رقم\s+الإصدار|النسخة)\s*(?:no\.?|number)?\s*[:#]\s*(?<v>v?\d{1,3}(?:\.\d{1,3}){0,3}[a-z]?)(?=$|[\s,;|)])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex VersionField();

    [GeneratedRegex(@"^(?:(?:document|policy)\s+)?(?:version|ver\.?|revision|rev\.?|الإصدار|رقم\s+الإصدار|النسخة)\s*(?:no\.?|number)?\s*[:#]?\s*(?<v>v?\d{1,3}(?:\.\d{1,3}){0,3}[a-z]?)\s*$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex VersionLine();
}
