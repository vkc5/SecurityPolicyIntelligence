using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SecurityPolicy.Application.Processing;

/// <summary>
/// Deterministic, meaning-preserving normalization of extracted text. It never translates, summarizes, reorders or
/// removes words, numbers, punctuation, section numbers, negations or repeated content. Rules (in order):
/// <list type="number">
/// <item>Line breaks: CRLF, CR, NEL, LS and PS become LF; tabs become spaces.</item>
/// <item>Removed: C0/C1 control characters (except LF), soft hyphen, zero-width space, word joiner, BOM, and
/// bidirectional embedding/override/isolate controls (U+202A–202E, U+2066–2069), which can disguise text.
/// ZWJ/ZWNJ and the LRM/RLM/ALM marks are kept because they carry meaning in Arabic and Persian.</item>
/// <item>Unicode NFC. Compatibility mapping (NFKC) is applied only to presentation-form characters:
/// Latin ligatures (U+FB00–FB06, e.g. "ﬁ" → "fi") and Arabic presentation forms (U+FB50–FDFF, U+FE70–FEFF), which
/// PDF fonts often emit instead of the base letters. Other characters (superscripts, full-width forms) are kept.</item>
/// <item>Dot leaders (five or more dots, optionally spaced, as in tables of contents) become a single ellipsis: they
/// are layout, and each dot would otherwise count as a token.</item>
/// <item>Every other space separator (no-break space, thin space, …) becomes an ASCII space.</item>
/// <item>Per line: runs of spaces collapse to one; leading and trailing spaces are removed.</item>
/// <item>Three or more consecutive line breaks collapse to one blank line (paragraph boundary kept).</item>
/// <item>The result is trimmed. Empty or whitespace-only input returns an empty string.</item>
/// </list>
/// </summary>
public static partial class TextNormalizer
{
    private static readonly string Leader = " " + Chars.Ellipsis + " ";

    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var cleaned = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            switch (c)
            {
                case '\r':
                    cleaned.Append('\n');
                    if (i + 1 < text.Length && text[i + 1] == '\n')
                    {
                        i++;
                    }

                    continue;
                case '\n' or Chars.NextLine or Chars.LineSeparator or Chars.ParagraphSeparator:
                    cleaned.Append('\n');
                    continue;
                case '\t':
                    cleaned.Append(' ');
                    continue;
            }

            if (IsRemoved(c))
            {
                continue;
            }

            cleaned.Append(c);
        }

        string composed = ApplyPresentationFormMapping(cleaned.ToString().Normalize(NormalizationForm.FormC));
        if (composed.Contains(".....", StringComparison.Ordinal) || composed.Contains(". . . . .", StringComparison.Ordinal))
        {
            composed = DotLeaders().Replace(composed, Leader);
        }

        var result = new StringBuilder(composed.Length);
        int newlines = 0;
        bool pendingSpace = false;
        foreach (char raw in composed)
        {
            char c = raw != ' ' && char.GetUnicodeCategory(raw) == UnicodeCategory.SpaceSeparator ? ' ' : raw;
            if (c == '\n')
            {
                pendingSpace = false; // trailing spaces before a line break are dropped
                newlines++;
                continue;
            }

            if (c == ' ')
            {
                pendingSpace = true;
                continue;
            }

            if (newlines > 0)
            {
                if (result.Length > 0)
                {
                    result.Append('\n', Math.Min(newlines, 2));
                }

                newlines = 0;
                pendingSpace = false; // leading spaces on a new line are dropped
            }
            else if (pendingSpace && result.Length > 0)
            {
                result.Append(' ');
            }

            pendingSpace = false;
            result.Append(c);
        }

        return result.ToString();
    }

    /// <summary>Collapses all whitespace (including line breaks) to single spaces. Used for headings and table cells.</summary>
    public static string NormalizeInline(string? text)
    {
        string normalized = Normalize(text);
        return normalized.IndexOf('\n') < 0 ? normalized : string.Join(' ', normalized.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    private static bool IsRemoved(char c) =>
        (char.IsControl(c) && c != '\n') ||
        c is Chars.SoftHyphen or Chars.ZeroWidthSpace or Chars.WordJoiner or Chars.ByteOrderMark ||
        c is >= (char)0x202A and <= (char)0x202E ||
        c is >= (char)0x2066 and <= (char)0x2069;

    // Five or more dots, each optionally followed by one space or tab (tables of contents, forms).
    [GeneratedRegex(@"[ \t]*(?:\.[ \t]?){5,}", RegexOptions.CultureInvariant)]
    private static partial Regex DotLeaders();

    private static string ApplyPresentationFormMapping(string text)
    {
        bool any = false;
        foreach (char c in text)
        {
            if (IsPresentationForm(c))
            {
                any = true;
                break;
            }
        }

        if (!any)
        {
            return text;
        }

        var builder = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            builder.Append(IsPresentationForm(c) ? c.ToString().Normalize(NormalizationForm.FormKC) : c);
        }

        return builder.ToString().Normalize(NormalizationForm.FormC);
    }

    private static bool IsPresentationForm(char c) =>
        c is >= (char)0xFB00 and <= (char)0xFB06 ||
        c is >= (char)0xFB50 and <= (char)0xFDFF ||
        c is >= (char)0xFE70 and <= (char)0xFEFE;
}

/// <summary>Named code points (kept as numeric constants so source files contain no invisible characters).</summary>
internal static class Chars
{
    public const char NextLine = (char)0x0085;
    public const char SoftHyphen = (char)0x00AD;
    public const char ZeroWidthSpace = (char)0x200B;
    public const char LineSeparator = (char)0x2028;
    public const char ParagraphSeparator = (char)0x2029;
    public const char WordJoiner = (char)0x2060;
    public const char ByteOrderMark = (char)0xFEFF;
    public const char ArabicQuestionMark = (char)0x061F;
    public const char Ellipsis = (char)0x2026;
    public const char RightDoubleQuote = (char)0x201D;
    public const char RightSingleQuote = (char)0x2019;
    public const char LatinExtendedBEnd = (char)0x024F;
}

/// <summary>
/// Deterministic token <em>estimate</em> (not an exact count for any specific model tokenizer). Each maximal run of
/// letters/digits/marks counts ceil(length / 4) when it is Latin script or digits, and ceil(length / 2.5)
/// otherwise (Arabic and other scripts tokenize into more pieces per character); every other non-space character
/// (punctuation, symbols) counts 1. English prose estimates within roughly ±25 % of common BPE tokenizers.
/// </summary>
public static class TokenEstimator
{
    public static int Estimate(ReadOnlySpan<char> text)
    {
        int tokens = 0;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (!IsWordChar(c))
            {
                // A symbol (or a surrogate pair such as an emoji) counts as one token.
                tokens++;
                i += char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
                continue;
            }

            int start = i;
            bool latin = true;
            while (i < text.Length && IsWordChar(text[i]))
            {
                latin &= text[i] <= Chars.LatinExtendedBEnd || char.IsDigit(text[i]);
                i++;
            }

            int length = i - start;
            tokens += latin ? (length + 3) / 4 : (int)Math.Ceiling(length / 2.5);
        }

        return tokens;
    }

    private static bool IsWordChar(char c) =>
        char.IsLetterOrDigit(c) || char.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;
}
