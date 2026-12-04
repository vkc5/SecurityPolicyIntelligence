using System.Text;
using System.Text.RegularExpressions;

namespace SecurityPolicy.Application.Retrieval;

/// <summary>
/// Deterministic detection of documents a question names explicitly: the full title (or detected title) as a phrase,
/// the title without its trailing document type ("password management" for "Password Management Policy") followed
/// by a document-type word, or the declared identifier (e.g. POL-SEC-001). Only documents in the caller's authorized
/// scope can be returned, so a title never reveals a document the caller cannot read.
/// </summary>
public static partial class DocumentReferences
{
    private static readonly HashSet<string> TypeWords = new(StringComparer.Ordinal)
    {
        "policy", "policies", "procedure", "procedures", "standard", "standards", "framework", "guideline", "guidelines", "plan", "manual",
        "سياسة", "سياسه", "إجراء", "اجراء", "معيار", "دليل"
    };

    public static IReadOnlyList<Guid> Detect(string text, RetrievalScope scope)
    {
        string normalized = " " + Normalize(text) + " ";
        var found = new List<Guid>();
        foreach (ScopeEntry entry in scope.Entries)
        {
            if (found.Contains(entry.DocumentId))
            {
                continue;
            }

            bool identifier = entry.DeclaredIdentifier is { Length: >= 4 } id &&
                normalized.Contains(" " + Normalize(id) + " ", StringComparison.Ordinal);
            if (identifier || Names(entry).Any(name => Mentions(normalized, name)))
            {
                found.Add(entry.DocumentId);
            }
        }

        foreach (PublicationMention mention in PublicationIdentifiers.Find(text, scope))
        {
            if (!found.Contains(mention.DocumentId))
            {
                found.Add(mention.DocumentId);
            }
        }

        return found;
    }

    private static IEnumerable<string> Names(ScopeEntry entry)
    {
        yield return entry.Title;
        if (!string.IsNullOrWhiteSpace(entry.DetectedTitle))
        {
            yield return entry.DetectedTitle;
        }
    }

    private static bool Mentions(string normalizedText, string title)
    {
        string[] words = Normalize(title).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 2)
        {
            return false; // one-word titles are too ambiguous to match deterministically
        }

        if (normalizedText.Contains(" " + string.Join(' ', words) + " ", StringComparison.Ordinal))
        {
            return true;
        }

        // "the password management policy" → core "password management" followed by any document-type word.
        int core = words.Length;
        while (core > 0 && TypeWords.Contains(words[core - 1]))
        {
            core--;
        }

        if (core < 2 || core == words.Length)
        {
            return false;
        }

        string phrase = " " + string.Join(' ', words[..core]) + " ";
        int index = normalizedText.IndexOf(phrase, StringComparison.Ordinal);
        if (index < 0)
        {
            return false;
        }

        string next = normalizedText[(index + phrase.Length)..].Split(' ', 2)[0];
        return TypeWords.Contains(next);
    }

    private static readonly HashSet<string> Connectives = new(StringComparer.Ordinal)
    {
        "and", "the", "for", "with", "from", "into", "our", "your", "و", "في", "من", "على",
        // Edition words name no topic: "version 1.1" must not ground any document whose title says "Version".
        "version", "revision", "edition", "update", "updated", "volume"
    };

    /// <summary>
    /// Whether the conversation text refers to the document: its identifier, or two distinctive words of its title (all
    /// of them for one-word titles; document-type words such as "policy" and connectives excluded; plurals tolerated).
    /// </summary>
    /// <param name="normalizedText">Text normalized with <see cref="Normalize"/>.</param>
    public static bool IsGrounded(ScopeEntry entry, string normalizedText)
    {
        string padded = " " + normalizedText + " ";
        if (entry.DeclaredIdentifier is { Length: >= 4 } id && padded.Contains(" " + Normalize(id) + " ", StringComparison.Ordinal))
        {
            return true;
        }

        if (PublicationIdentifiers.Find(normalizedText, new RetrievalScope([entry])).Count > 0)
        {
            return true;
        }

        HashSet<string> stems = normalizedText.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Stem).ToHashSet(StringComparer.Ordinal);
        List<string> words = Normalize(entry.Title).Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length >= 3 && !TypeWords.Contains(w) && !Connectives.Contains(w)).Distinct().ToList();
        if (words.Count == 0)
        {
            return false;
        }

        int present = words.Count(w => stems.Contains(Stem(w)));
        return present >= Math.Min(2, words.Count);
    }

    /// <summary>Removes a document title (with a leading "according to the", "in the", "of the", …) from a sentence.</summary>
    public static string RemoveTitle(string text, ScopeEntry entry)
    {
        string[] words = entry.Title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 2)
        {
            return text;
        }

        string title = string.Join(@"\s+", words.Select(Regex.Escape));
        string result = Regex.Replace(text,
            @"(?:,?\s*(?:according to|as stated in|stated in|as defined in|in|of|from|under|within|per|regarding)\s+)?(?:the\s+)?" + title,
            string.Empty, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        return Spaces().Replace(result, " ").Replace(" ?", "?", StringComparison.Ordinal).Trim();
    }

    private static string Stem(string word)
    {
        string singular = word.Length > 4 && word.EndsWith('s') && !word.EndsWith("ss", StringComparison.Ordinal) ? word[..^1] : word;
        return singular.Length > 6 ? singular[..6] : singular;
    }

    /// <summary>Lowercase letters and digits separated by single spaces (identifiers keep their hyphens).</summary>
    public static string Normalize(string value)
    {
        string text = QueryAnalyzer.Normalize(value).ToLowerInvariant();
        var builder = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            builder.Append(char.IsLetterOrDigit(c) || c == '-' ? c : ' ');
        }

        return Spaces().Replace(builder.ToString(), " ").Trim();
    }

    [GeneratedRegex(" {2,}", RegexOptions.CultureInvariant)]
    private static partial Regex Spaces();
}

/// <summary>
/// Distinguishes external frameworks and standards (NIST, ISO/IEC, CIS, PCI DSS, …) from the organization's own
/// documents, using the title, detected title, identifier, category and the opening text of the document. Used only to
/// label evidence for the model ("framework recommendation" versus "company policy"); it never affects access.
/// </summary>
public static partial class SourceKinds
{
    public static bool IsExternalFramework(ScopeEntry entry, string? openingText)
    {
        string metadata = string.Join(" | ", entry.Title, entry.DetectedTitle, entry.DeclaredIdentifier, entry.CategoryName,
            entry.PublicationIdentifier, string.Join(" | ", entry.AlternativeIdentifiers ?? []));
        return Publisher().IsMatch(metadata) || ExternalCategory().IsMatch(entry.CategoryName ?? string.Empty) ||
            (openingText is { Length: > 0 } opening && Publisher().IsMatch(opening.Length > 4000 ? opening[..4000] : opening));
    }

    /// <summary>
    /// Labels for the model. Documents not recognized as external publications are only "in the organization's library":
    /// administrators also upload external guidance, so the label never claims that the organization wrote a document.
    /// </summary>
    public static string Describe(bool external) => external ? "external publication (standard, framework or guidance)" : "document in the organization's library";

    [GeneratedRegex(@"\bNIST\b|National Institute of Standards and Technology|\bISO(?:/IEC)?\s?\d{4,5}|\bIEC\s?\d{4,5}|\bCIS Controls?\b|\bPCI[ -]?DSS\b|\bCOBIT\b|\bOWASP\b|\bENISA\b|\bSOC ?2\b|\bHIPAA\b|\bGDPR\b|Cybersecurity Framework|Special Publication 800|\bSP 800-\d+|\bFIPS\s?\d{3}|\bRFC\s?\d{3,5}\b|Request for Comments|\bIETF\b|\bCISA\b|Cybersecurity and Infrastructure Security Agency|\bNCSC\b|National Cyber Security Centre|\bFIRST\.org\b|Forum of Incident Response|\bITU(?:-[TD])?\b|International Telecommunication Union|National Cybersecurity Authority|Cloud Security Alliance", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Publisher();

    /// <summary>Category names such as "External frameworks" or "Regulations".</summary>
    [GeneratedRegex(@"framework|external|regulat|industry standard", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExternalCategory();
}
