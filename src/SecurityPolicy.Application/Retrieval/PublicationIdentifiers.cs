using System.Text;

namespace SecurityPolicy.Application.Retrieval;

/// <summary>A document in scope that a text names by its publication identifier.</summary>
/// <param name="DocumentId">The named document (always from the caller's authorized scope).</param>
/// <param name="Mention">The words of the text that name it, as written.</param>
/// <param name="RequestedRevision">Revision number the text asks for ("Rev. 2" → "2"), when it gives one.</param>
/// <param name="DocumentRevision">Revision number in the document's identifier, when it has one.</param>
public sealed record PublicationMention(Guid DocumentId, string Mention, string? RequestedRevision, string? DocumentRevision)
{
    /// <summary>The text asks for a different revision than the one the library holds (e.g. Rev. 2 of a Rev. 3 document).</summary>
    public bool IsOtherRevision => RequestedRevision is not null && DocumentRevision is not null &&
        !string.Equals(RequestedRevision, DocumentRevision, StringComparison.Ordinal);
}

/// <summary>
/// Recognizes publication identifiers (e.g. "NIST SP 800-53 Rev. 5", "RFC 9325", "ECC-2:2024", "CSF 2.0", "CVSS v4.0") in
/// free text, independently of spelling: case, separators ("800-53", "800 53", "800‑53"), revision forms ("Rev. 5",
/// "Revision 5", "r5"), a "v" before version numbers, "Special Publication" for "SP" and optional leading publisher words
/// ("NIST"). Identifiers come from document metadata set by administrators (publication identifier and alternative
/// identifiers), so recognition works for any uploaded publication and is limited to the caller's scope.
/// <para>
/// Distinctions: a publication identifier names a whole publication; control identifiers (AC-2, 03.05.07) are parts of
/// a publication and are handled by <see cref="QueryAnalyzer"/>; the revision in an identifier is the publisher's
/// edition, unrelated to the system's document version number; other numbers in a text are requirement values. A match
/// must end at a token boundary, so "SP 800-53" never matches "SP 800-53A" and "RFC 9325" never matches "RFC 93251".
/// </para>
/// </summary>
public static class PublicationIdentifiers
{
    /// <summary>Series words that name standards documents; an unmatched mention of one of these is a request for a publication.</summary>
    private static readonly HashSet<string> StandardSeries = new(StringComparer.Ordinal)
    {
        "sp", "rfc", "fips", "iso", "iec", "nistir", "ir", "cswp"
    };

    private sealed record Token(string Text, bool Attached, char Separator, int Start, int End, bool IsRevisionMarker)
    {
        public bool IsNumber => Text.Length > 0 && Text.All(char.IsAsciiDigit);
    }

    private sealed record MatchResult(int Start, int End, int NextToken, string? RequestedRevision);

    /// <summary>
    /// The documents in <paramref name="scope"/> that <paramref name="text"/> names by publication identifier (primary or
    /// alternative). The longest matching variant wins; one mention per document.
    /// </summary>
    public static IReadOnlyList<PublicationMention> Find(string text, RetrievalScope scope)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        List<Token> query = Tokenize(text);
        var found = new Dictionary<Guid, (PublicationMention Mention, int Length)>();
        foreach (ScopeEntry entry in scope.Entries)
        {
            foreach (string identifier in Identifiers(entry))
            {
                string? revision = Revision(identifier);
                foreach (string[] variant in Variants(identifier))
                {
                    if (Match(query, variant) is not { } match ||
                        (found.TryGetValue(entry.DocumentId, out var existing) && existing.Length >= variant.Length))
                    {
                        continue;
                    }

                    found[entry.DocumentId] = (new PublicationMention(entry.DocumentId, text[match.Start..match.End], match.RequestedRevision, revision), variant.Length);
                }
            }
        }

        return [.. found.Values.Select(v => v.Mention)];
    }

    /// <summary>
    /// Mentions of standards-series publications ("SP 800-999", "RFC 1234", "ISO 27001") that no document in
    /// <paramref name="scope"/> carries as publication identifier, alternative identifier, title, detected title or
    /// declared identifier. Used to say that a requested publication is not available instead of answering from other
    /// documents. Only a series word followed by a number of at least three digits counts, so control identifiers
    /// ("AC-2"), protocol versions ("TLS 1.3") and ordinary words never do.
    /// </summary>
    public static IReadOnlyList<string> FindUnavailable(string text, RetrievalScope scope)
    {
        List<Token> tokens = Tokenize(text);
        var unavailable = new List<string>();
        for (int i = 0; i + 1 < tokens.Count; i++)
        {
            if (!StandardSeries.Contains(tokens[i].Text) || !tokens[i + 1].IsNumber || tokens[i + 1].Text.Length < 3)
            {
                continue;
            }

            // The identifier continues over joined parts ("800-999", "27001:2022", "53A") and a revision ("Rev. 2").
            int end = i + 1;
            while (end + 1 < tokens.Count)
            {
                Token next = tokens[end + 1];
                bool joined = next.Attached || next.Separator is '-' or '.' or ':';
                bool revision = next.IsRevisionMarker || tokens[end].IsRevisionMarker;
                if (!joined && !revision)
                {
                    break;
                }

                end++;
            }

            string mention = text[tokens[i].Start..tokens[end].End];
            if (Find(mention, scope).Count == 0 && !NamedByTitle(mention, scope))
            {
                unavailable.Add(mention);
            }

            i = end;
        }

        return unavailable.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Replaces mentions of the identifiers of <paramref name="entries"/> in <paramref name="text"/> with a neutral word, so
    /// that the numbers inside a publication identifier ("800", "53" in "SP 800-53") are not mistaken for requirement
    /// values by the answer validator. Every other number stays in the text.
    /// </summary>
    public static string RemoveMentions(string text, IEnumerable<ScopeEntry> entries, string replacement = "publication")
    {
        List<ScopeEntry> list = entries.DistinctBy(e => e.DocumentId).ToList();
        if (list.Count == 0 || string.IsNullOrEmpty(text))
        {
            return text;
        }

        List<Token> tokens = Tokenize(text);
        var spans = new List<(int Start, int End)>();
        foreach (string[] variant in list.SelectMany(Identifiers).SelectMany(Variants))
        {
            int from = 0;
            while (Match(tokens, variant, from) is { } match)
            {
                spans.Add((match.Start, match.End));
                from = match.NextToken;
            }
        }

        if (spans.Count == 0)
        {
            return text;
        }

        var merged = new List<(int Start, int End)>();
        foreach ((int start, int end) in spans.OrderBy(s => s.Start))
        {
            if (merged.Count > 0 && start <= merged[^1].End)
            {
                merged[^1] = (merged[^1].Start, Math.Max(end, merged[^1].End));
            }
            else
            {
                merged.Add((start, end));
            }
        }

        var builder = new StringBuilder(text);
        for (int k = merged.Count - 1; k >= 0; k--)
        {
            builder.Remove(merged[k].Start, merged[k].End - merged[k].Start).Insert(merged[k].Start, replacement);
        }

        return builder.ToString();
    }

    /// <summary>The comparable form of an identifier ("NIST SP 800-53 Rev. 5" → "nist sp 800 53 r 5"), for tests and diagnostics.</summary>
    public static string Canonical(string identifier) =>
        string.Join(' ', Tokenize(identifier).Select(t => t.IsRevisionMarker ? "r" : t.Text));

    /// <summary>The token variants that name the publication, as used for matching (for tests and diagnostics).</summary>
    public static IReadOnlyList<string> VariantsOf(string identifier) => [.. Variants(identifier).Select(v => string.Join(' ', v))];

    private static IEnumerable<string> Identifiers(ScopeEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.PublicationIdentifier))
        {
            yield return entry.PublicationIdentifier;
        }

        foreach (string alternative in entry.AlternativeIdentifiers ?? [])
        {
            if (!string.IsNullOrWhiteSpace(alternative))
            {
                yield return alternative;
            }
        }
    }

    /// <summary>
    /// The identifier (revision markers removed, the revision number kept); the same without its revision
    /// ("SP 800-53 Rev. 5" → "SP 800-53"); the same without a trailing ".0" ("CSF 2.0" → "CSF 2"); and each of these
    /// without leading publisher words, as long as a series word ("SP 800-53") or a number of three or more digits followed
    /// by another number ("800-53") remains. Single words and lone short numbers are never variants.
    /// </summary>
    private static IEnumerable<string[]> Variants(string identifier)
    {
        List<Token> tokens = Tokenize(identifier);
        var bases = new List<List<Token>> { tokens };
        int marker = tokens.FindIndex(t => t.IsRevisionMarker);
        if (marker > 0)
        {
            bases.Add(tokens[..marker]);
        }

        if (tokens.Count >= 3 && tokens[^1].Text == "0" && tokens[^1].Separator == '.' && tokens[^2].IsNumber)
        {
            bases.Add(tokens[..^1]);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (List<Token> body in bases)
        {
            for (int skip = 0; skip < body.Count; skip++)
            {
                if (skip > 0 && (body[skip - 1].IsNumber || body[skip - 1].IsRevisionMarker))
                {
                    break; // only leading words (publishers) can be left out, never part of the number
                }

                List<Token> rest = body[skip..];
                bool keepsSeries = StandardSeries.Contains(rest[0].Text);
                bool keepsNumber = rest[0].IsNumber && rest[0].Text.Length >= 3 && rest.Count(t => t.IsNumber) >= 2;
                if (skip > 0 && !keepsSeries && !keepsNumber)
                {
                    continue;
                }

                string[] words = [.. rest.Where(t => !t.IsRevisionMarker).Select(t => t.Text)];
                bool usable = words.Length >= 2 || (words.Length == 1 && words[0].Any(char.IsAsciiDigit) && words[0].Any(char.IsLetter) && words[0].Length >= 3);
                if (usable && seen.Add(string.Join(' ', words)))
                {
                    yield return words;
                }
            }
        }
    }

    private static MatchResult? Match(List<Token> query, string[] variant, int from = 0)
    {
        // Compare on the query without revision markers, mapping back to the original token positions.
        List<int> positions = [.. Enumerable.Range(0, query.Count).Where(i => !query[i].IsRevisionMarker)];
        for (int p = 0; p + variant.Length <= positions.Count; p++)
        {
            int first = positions[p];
            if (first < from)
            {
                continue;
            }

            bool equal = true;
            for (int k = 0; k < variant.Length && equal; k++)
            {
                equal = query[positions[p + k]].Text == variant[k];
            }

            if (!equal)
            {
                continue;
            }

            int last = positions[p + variant.Length - 1];
            // Boundaries: no attached suffix or joined number after the identifier ("53A", "53-1"); no start inside a
            // longer word or number ("1800-53", "XSP 800").
            if (last + 1 < query.Count && !query[last + 1].IsRevisionMarker &&
                (query[last + 1].Attached || (query[last + 1].IsNumber && query[last].IsNumber && query[last + 1].Separator is '-' or '.' or ':')))
            {
                continue;
            }

            if (first > 0 && (query[first].Attached || (query[first].IsNumber && query[first - 1].IsNumber && query[first].Separator is '-' or '.' or ':')))
            {
                continue;
            }

            // A revision written right after the identifier ("Rev. 2", "r2").
            string? requested = null;
            int end = query[last].End, next = last + 1;
            if (last + 2 < query.Count && query[last + 1].IsRevisionMarker && query[last + 2].IsNumber)
            {
                requested = TrimNumber(query[last + 2].Text);
                end = query[last + 2].End;
                next = last + 3;
            }

            return new MatchResult(query[first].Start, end, next, requested);
        }

        return null;
    }

    private static string? Revision(string identifier)
    {
        List<Token> tokens = Tokenize(identifier);
        int marker = tokens.FindIndex(t => t.IsRevisionMarker);
        return marker >= 0 && marker + 1 < tokens.Count && tokens[marker + 1].IsNumber ? TrimNumber(tokens[marker + 1].Text) : null;
    }

    private static string TrimNumber(string number)
    {
        string trimmed = number.TrimStart('0');
        return trimmed.Length == 0 ? "0" : trimmed;
    }

    private static bool NamedByTitle(string mention, RetrievalScope scope)
    {
        string[] words = [.. Tokenize(mention).Where(t => !t.IsRevisionMarker).Select(t => t.Text)];
        foreach (ScopeEntry entry in scope.Entries)
        {
            foreach (string? name in new[] { entry.Title, entry.DetectedTitle, entry.DeclaredIdentifier })
            {
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                string[] title = [.. Tokenize(name).Where(t => !t.IsRevisionMarker).Select(t => t.Text)];
                for (int i = 0; i + words.Length <= title.Length; i++)
                {
                    if (words.AsSpan().SequenceEqual(title.AsSpan(i, words.Length)))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Lower-case letter and digit runs (NFKC; letter/digit boundaries split: "53r5" → 53, r, 5), with whether each run is
    /// attached to the previous one and the separator before it. "rev", "revision" and a single "r" before a number are
    /// revision markers; "v", "ver" and "version" before a number are dropped; "special publication" → "sp"; "nistir" →
    /// nist, ir. Positions refer to <paramref name="text"/> (NFKC keeps them for the characters identifiers use).
    /// </summary>
    private static List<Token> Tokenize(string text)
    {
        var raw = new List<(string Text, bool Attached, char Separator, int Start, int End)>();
        char separator = ' ';
        bool afterToken = false;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (!char.IsLetterOrDigit(c))
            {
                separator = char.IsWhiteSpace(c) ? ' ' : c is '‐' or '‑' or '‒' or '–' or '—' ? '-' : c;
                afterToken = false;
                i++;
                continue;
            }

            int start = i;
            bool digit = char.IsDigit(c);
            while (i < text.Length && char.IsLetterOrDigit(text[i]) && char.IsDigit(text[i]) == digit)
            {
                i++;
            }

            string value = text[start..i].Normalize(NormalizationForm.FormKC).ToLowerInvariant();
            raw.Add((digit ? AsciiDigits(value) : value, afterToken, afterToken ? '\0' : separator, start, i));
            afterToken = true;
            separator = ' ';
        }

        var tokens = new List<Token>(raw.Count);
        for (int k = 0; k < raw.Count; k++)
        {
            (string value, bool attached, char sep, int start, int end) = raw[k];
            bool nextIsNumber = k + 1 < raw.Count && raw[k + 1].Text.All(char.IsAsciiDigit);
            if (value == "special" && k + 1 < raw.Count && raw[k + 1].Text == "publication")
            {
                tokens.Add(new Token("sp", attached, sep, start, raw[k + 1].End, false));
                k++;
            }
            else if (value == "nistir")
            {
                tokens.Add(new Token("nist", attached, sep, start, start + 4, false));
                tokens.Add(new Token("ir", true, '\0', start + 4, end, false));
            }
            else if (value is "rev" or "revision" or "r" && nextIsNumber)
            {
                tokens.Add(new Token("r", attached, sep, start, end, true));
            }
            else if (value is not ("v" or "ver" or "version") || !nextIsNumber)
            {
                tokens.Add(new Token(value, attached, sep, start, end, false));
            }
        }

        return tokens;
    }

    private static string AsciiDigits(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            builder.Append(char.IsAsciiDigit(c) ? c : (char)('0' + (int)char.GetNumericValue(c)));
        }

        return builder.ToString();
    }
}
