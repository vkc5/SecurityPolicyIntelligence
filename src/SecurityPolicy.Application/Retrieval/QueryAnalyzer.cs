using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SecurityPolicy.Application.Retrieval;

public enum IdentifierKind
{
    /// <summary>Security control, e.g. AC-2 (NIST SP 800-53 style).</summary>
    Control,
    /// <summary>Control enhancement, e.g. AC-2(3).</summary>
    ControlEnhancement,
    /// <summary>Framework subcategory/category, e.g. PR.AA-01, GV.RM.</summary>
    FrameworkOutcome,
    /// <summary>Document or policy identifier, e.g. POL-SEC-001.</summary>
    DocumentIdentifier,
    /// <summary>Numbered section or clause, e.g. "Section 4.2", "A.5.1".</summary>
    Section
}

/// <summary>
/// One structured identifier found in a question, with PostgreSQL (ARE) regular expressions that match it exactly
/// with boundaries — AC-2 never matches AC-20 or AC-2(3)'s parent as an exact enhancement.
/// </summary>
/// <param name="TextPattern">Matches the identifier inside chunk text.</param>
/// <param name="HeadingPattern">Matches a heading that starts with the identifier (the section of that identifier).</param>
/// <param name="StructuralTextPattern">For enhancements: matches "(3)" at a line start inside the parent control's section.</param>
/// <param name="ParentHeadingPattern">For enhancements: the parent control's heading (the section that defines the enhancement).</param>
public sealed record QueryIdentifier(IdentifierKind Kind, string Display, string TextPattern, string? HeadingPattern, string? StructuralTextPattern,
    string? ParentHeadingPattern = null);

public sealed record QueryAnalysis(
    string Question,
    IReadOnlyList<QueryIdentifier> Identifiers,
    IReadOnlyList<string> SearchTerms,
    bool IsArabic,
    bool AsksForDocumentFurniture)
{
    public string Language => IsArabic ? "ar" : "en";
}

/// <summary>Deterministic analysis of a question before retrieval (no AI involved).</summary>
public static partial class QueryAnalyzer
{
    public const int MaximumSearchTerms = 32;
    private const int MaximumIdentifiers = 8;

    public static QueryAnalysis Analyze(string question)
    {
        string text = Normalize(question);
        var identifiers = new List<QueryIdentifier>();
        var consumed = new List<(int Start, int End)>();

        void Add(QueryIdentifier identifier, Match match)
        {
            if (identifiers.Count < MaximumIdentifiers && identifiers.All(i => i.Display != identifier.Display))
            {
                identifiers.Add(identifier);
            }

            consumed.Add((match.Index, match.Index + match.Length));
        }

        bool Overlaps(Match m) => consumed.Any(c => m.Index < c.End && m.Index + m.Length > c.Start);

        foreach (Match m in FrameworkOutcome().Matches(text))
        {
            string function = m.Groups["fn"].Value.ToUpperInvariant();
            string category = m.Groups["cat"].Value.ToUpperInvariant();
            string display = m.Groups["num"].Success ? $"{function}.{category}-{m.Groups["num"].Value}" : $"{function}.{category}";
            string literal = Escape(display);
            Add(new QueryIdentifier(IdentifierKind.FrameworkOutcome, display,
                m.Groups["num"].Success ? $"(^|[^A-Za-z0-9.]){literal}($|[^0-9])" : $"(^|[^A-Za-z0-9.]){literal}($|[^A-Za-z])",
                $"^{literal}($|[^0-9A-Za-z])", null), m);
        }

        foreach (Match m in Control().Matches(text))
        {
            if (Overlaps(m))
            {
                continue;
            }

            string family = m.Groups["family"].Value.ToUpperInvariant();
            string number = int.Parse(m.Groups["number"].Value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
            string control = $"{family}-{number}";
            if (m.Groups["enh"].Success)
            {
                string enhancement = int.Parse(m.Groups["enh"].Value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
                Add(new QueryIdentifier(IdentifierKind.ControlEnhancement, $"{control}({enhancement})",
                    $"(^|[^A-Za-z0-9-]){Escape(control)} ?\\({enhancement}\\)",
                    $"^{Escape(control)} ?\\({enhancement}\\)",
                    $"(^|\\n)\\({enhancement}\\)[ \\t]",
                    $"^{Escape(control)}($|[^0-9(])"), m);
            }
            else
            {
                Add(new QueryIdentifier(IdentifierKind.Control, control,
                    $"(^|[^A-Za-z0-9-]){Escape(control)}($|[^0-9])",
                    $"^{Escape(control)}($|[^0-9(])", null), m);
            }
        }

        foreach (Match m in DocumentIdentifier().Matches(text))
        {
            if (Overlaps(m) || !m.Value.Any(char.IsDigit))
            {
                continue;
            }

            string display = m.Value.ToUpperInvariant();
            Add(new QueryIdentifier(IdentifierKind.DocumentIdentifier, display,
                $"(^|[^A-Za-z0-9-]){Escape(display)}($|[^A-Za-z0-9-])", null, null), m);
        }

        foreach (Match m in Section().Matches(text))
        {
            if (Overlaps(m))
            {
                continue;
            }

            string number = m.Groups["num"].Value.ToUpperInvariant().TrimEnd('.');
            string literal = Escape(number);
            Add(new QueryIdentifier(IdentifierKind.Section, number,
                $"(^|[^0-9A-Za-z.]){literal}($|[^0-9.]|\\.[^0-9])",
                $"^({literal}|(Section|Clause|Annex|Appendix) {literal})($|[^0-9.]|\\.[^0-9])", null), m);
        }

        return new QueryAnalysis(question, identifiers, SearchTerms(text), IsArabic(text), AsksForFurniture(text) || AsksForMetadata(text));
    }

    /// <summary>
    /// Whether the question asks about document-control metadata (owner, approver, effective or review dates, version,
    /// document identifier). Such details usually sit in title blocks and document-control tables, which are otherwise
    /// down-ranked as front matter.
    /// </summary>
    public static bool AsksForMetadata(string text) => Metadata().IsMatch(text);

    /// <summary>Lowercased word terms (letters and digits only) for full-text search, without duplicates.</summary>
    public static IReadOnlyList<string> SearchTerms(string text)
    {
        var terms = new List<string>();
        foreach (Match m in Word().Matches(text))
        {
            string term = m.Value.ToLowerInvariant();
            if (term.Length >= 2 && !terms.Contains(term))
            {
                terms.Add(term);
                if (terms.Count == MaximumSearchTerms)
                {
                    break;
                }
            }
        }

        return terms;
    }

    public static bool IsArabic(string text)
    {
        int letters = 0, arabic = 0;
        foreach (char c in text)
        {
            if (char.IsLetter(c))
            {
                letters++;
                if (c is >= (char)0x0600 and <= (char)0x06FF or >= (char)0x0750 and <= (char)0x077F)
                {
                    arabic++;
                }
            }
        }

        return letters > 0 && arabic * 10 >= letters * 3;
    }

    /// <summary>Whether the question is about publication metadata or contents pages, which are otherwise down-ranked.</summary>
    public static bool AsksForFurniture(string text) => Furniture().IsMatch(text);

    /// <summary>NFKC, Arabic-Indic digits to ASCII, collapsed whitespace. Used for analysis only (never for stored text).</summary>
    public static string Normalize(string value)
    {
        string text = (value ?? string.Empty).Normalize(NormalizationForm.FormKC);
        var builder = new StringBuilder(text.Length);
        bool space = false;
        foreach (char c in text)
        {
            char d = c is >= (char)0x0660 and <= (char)0x0669 ? (char)('0' + (c - 0x0660))
                : c is >= (char)0x06F0 and <= (char)0x06F9 ? (char)('0' + (c - 0x06F0))
                : c;
            if (char.IsWhiteSpace(d) || char.IsControl(d))
            {
                space = builder.Length > 0;
                continue;
            }

            if (space)
            {
                builder.Append(' ');
                space = false;
            }

            builder.Append(d);
        }

        return builder.ToString();
    }

    /// <summary>Escapes a literal for a PostgreSQL ARE (identifiers contain letters, digits, '.', '-', '(', ')').</summary>
    public static string Escape(string literal)
    {
        var builder = new StringBuilder(literal.Length * 2);
        foreach (char c in literal)
        {
            if (char.IsAsciiLetterOrDigit(c) || c == '-')
            {
                builder.Append(c);
            }
            else if (c is '.' or '(' or ')' or '[' or ']' or '{' or '}' or '*' or '+' or '?' or '^' or '$' or '|' or '\\')
            {
                builder.Append('\\').Append(c);
            }
            else if (c == ' ')
            {
                builder.Append(' ');
            }
            else
            {
                throw new ArgumentException("Unsupported identifier character.", nameof(literal));
            }
        }

        return builder.ToString();
    }

    [GeneratedRegex(@"(?<![A-Za-z0-9.])(?<fn>GV|ID|PR|DE|RS|RC)\.(?<cat>[A-Z]{2})(?:-(?<num>\d{2}))?(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FrameworkOutcome();

    [GeneratedRegex(@"(?<![A-Za-z0-9-])(?<family>[A-Za-z]{2})-(?<number>\d{1,2})(?:\s?\((?<enh>\d{1,2})\))?(?![0-9A-Za-z-])", RegexOptions.CultureInvariant)]
    private static partial Regex Control();

    [GeneratedRegex(@"(?<![A-Za-z0-9-])[A-Z]{2,6}(?:-[A-Z0-9]{1,8}){1,4}(?![A-Za-z0-9-])", RegexOptions.CultureInvariant)]
    private static partial Regex DocumentIdentifier();

    [GeneratedRegex(@"(?:\b(?:section|clause|sect\.|§|annex|appendix)\s*|البند\s*|القسم\s*|الفقرة\s*|(?<![A-Za-z0-9.])(?=A\.\d))(?<num>(?:[A-Z]\.)?\d+(?:\.\d+){0,4})(?![0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Section();

    [GeneratedRegex(@"[\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    [GeneratedRegex(@"\b(table of contents|contents page|publication date|published|publisher|author|authors|acknowledg\w*|copyright|abstract|errata|bibliograph\w*|references section|cover page)\b|جدول المحتويات|المحتويات|تاريخ النشر|المؤلف", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Furniture();

    [GeneratedRegex(@"\b(owner|owns|owned|approv\w*|effective|takes? effect|in force|review date|next review|due for review|version|revision|document id|policy id|standard id|identifier|document control|issued|issue date|who wrote|author)\b|مالك|يملك|اعتماد|اعتمد|تاريخ السريان|ساري|تاريخ المراجعة|الإصدار|رقم السياسة", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Metadata();
}
