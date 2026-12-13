using System.Text.RegularExpressions;

namespace SecurityPolicy.Application.Documents;

public enum DiffKind
{
    Unchanged,
    Added,
    Removed,
    Modified
}

/// <summary>One aligned block pair: Old/New index refer to the input lists (null when the side is absent).</summary>
public sealed record DiffRow(DiffKind Kind, int? OldIndex, int? NewIndex, IReadOnlyList<DiffSegment>? Segments);

public sealed record DiffSegment(DiffKind Kind, string Text);

public sealed record DiffResult(IReadOnlyList<DiffRow> Rows, bool Approximate);

/// <summary>
/// Deterministic text comparison used by version comparison (no model involved). Blocks (paragraphs, headings, list
/// items, table rows) are aligned with Myers' O(ND) algorithm on whitespace-normalized text; adjacent removed/added
/// blocks that are similar become "modified" with a word-level diff. If the number of differences exceeds the bound,
/// the remaining region is reported as removed + added and the result is flagged approximate.
/// </summary>
public static partial class TextDiff
{
    public const int MaximumBlockEdits = 2000;
    public const int MaximumWordEdits = 400;
    public const double ModifiedSimilarity = 0.5;

    public static DiffResult Compare(IReadOnlyList<string> oldBlocks, IReadOnlyList<string> newBlocks)
    {
        string[] a = [.. oldBlocks.Select(Normalize)];
        string[] b = [.. newBlocks.Select(Normalize)];
        (List<(DiffKind Kind, int? Old, int? New)> ops, bool approximate) = Myers(a, b, MaximumBlockEdits);
        var rows = new List<DiffRow>(ops.Count);
        int i = 0;
        while (i < ops.Count)
        {
            if (ops[i].Kind == DiffKind.Unchanged)
            {
                rows.Add(new DiffRow(DiffKind.Unchanged, ops[i].Old, ops[i].New, null));
                i++;
                continue;
            }

            // A run of removals and additions between two unchanged blocks: pair similar blocks in order.
            var removed = new List<int>();
            var added = new List<int>();
            while (i < ops.Count && ops[i].Kind != DiffKind.Unchanged)
            {
                if (ops[i].Kind == DiffKind.Removed)
                {
                    removed.Add(ops[i].Old!.Value);
                }
                else
                {
                    added.Add(ops[i].New!.Value);
                }

                i++;
            }

            rows.AddRange(Pair(removed, added, oldBlocks, newBlocks));
        }

        return new DiffResult(rows, approximate);
    }

    private static IEnumerable<DiffRow> Pair(List<int> removed, List<int> added, IReadOnlyList<string> oldBlocks, IReadOnlyList<string> newBlocks)
    {
        int r = 0, a = 0;
        while (r < removed.Count || a < added.Count)
        {
            if (r < removed.Count && a < added.Count)
            {
                string before = oldBlocks[removed[r]];
                string after = newBlocks[added[a]];
                if (Similarity(before, after) >= ModifiedSimilarity)
                {
                    yield return new DiffRow(DiffKind.Modified, removed[r], added[a], Words(before, after));
                    r++;
                    a++;
                    continue;
                }

                // Not similar: emit whichever comes first in reading order relative to the other side's remainder.
                if (removed.Count - r >= added.Count - a)
                {
                    yield return new DiffRow(DiffKind.Removed, removed[r++], null, null);
                }
                else
                {
                    yield return new DiffRow(DiffKind.Added, null, added[a++], null);
                }

                continue;
            }

            yield return r < removed.Count
                ? new DiffRow(DiffKind.Removed, removed[r++], null, null)
                : new DiffRow(DiffKind.Added, null, added[a++], null);
        }
    }

    /// <summary>Word-level segments of a modified block (whitespace kept with the following word).</summary>
    public static IReadOnlyList<DiffSegment> Words(string before, string after)
    {
        string[] a = Tokenize(before);
        string[] b = Tokenize(after);
        (List<(DiffKind Kind, int? Old, int? New)> ops, _) = Myers([.. a.Select(t => t.Trim())], [.. b.Select(t => t.Trim())], MaximumWordEdits);
        var segments = new List<DiffSegment>();
        foreach ((DiffKind kind, int? old, int? @new) in ops)
        {
            string text = kind == DiffKind.Added ? b[@new!.Value] : a[old!.Value];
            if (segments.Count > 0 && segments[^1].Kind == kind)
            {
                segments[^1] = segments[^1] with { Text = segments[^1].Text + text };
            }
            else
            {
                segments.Add(new DiffSegment(kind, text));
            }
        }

        return segments;
    }

    /// <summary>Jaccard similarity of the word sets (case-insensitive).</summary>
    public static double Similarity(string a, string b)
    {
        var x = new HashSet<string>(WordRegex().Matches(a.ToLowerInvariant()).Select(m => m.Value));
        var y = new HashSet<string>(WordRegex().Matches(b.ToLowerInvariant()).Select(m => m.Value));
        if (x.Count == 0 && y.Count == 0)
        {
            return 1;
        }

        int common = x.Count(y.Contains);
        return common / (double)(x.Count + y.Count - common);
    }

    public static int WordCount(string text) => WordRegex().Count(text);

    public static string Normalize(string text) => WhitespaceRegex().Replace(text, " ").Trim();

    private static string[] Tokenize(string text) => [.. TokenRegex().Matches(text).Select(m => m.Value)];

    /// <summary>
    /// Myers' greedy shortest edit script. Returns the operations in order (Unchanged/Removed/Added with indexes) and
    /// whether the edit bound was reached (the unmatched middle is then reported as removed + added).
    /// </summary>
    internal static (List<(DiffKind Kind, int? Old, int? New)> Ops, bool Approximate) Myers(string[] a, string[] b, int maximumEdits)
    {
        // Common prefix and suffix are matched directly (fast path for mostly unchanged documents).
        int prefix = 0;
        while (prefix < a.Length && prefix < b.Length && a[prefix] == b[prefix])
        {
            prefix++;
        }

        int suffix = 0;
        while (suffix < a.Length - prefix && suffix < b.Length - prefix && a[a.Length - 1 - suffix] == b[b.Length - 1 - suffix])
        {
            suffix++;
        }

        var ops = new List<(DiffKind, int?, int?)>(a.Length + b.Length);
        for (int k = 0; k < prefix; k++)
        {
            ops.Add((DiffKind.Unchanged, k, k));
        }

        int n = a.Length - prefix - suffix, m = b.Length - prefix - suffix;
        bool approximate = false;
        List<(DiffKind, int?, int?)>? middle = MiddleSnake(a, b, prefix, n, m, Math.Min(maximumEdits, n + m));
        if (middle is null)
        {
            approximate = true;
            middle = [];
            for (int k = 0; k < n; k++)
            {
                middle.Add((DiffKind.Removed, prefix + k, null));
            }

            for (int k = 0; k < m; k++)
            {
                middle.Add((DiffKind.Added, null, prefix + k));
            }
        }

        ops.AddRange(middle);
        for (int k = 0; k < suffix; k++)
        {
            ops.Add((DiffKind.Unchanged, a.Length - suffix + k, b.Length - suffix + k));
        }

        return (ops, approximate);
    }

    private static List<(DiffKind, int?, int?)>? MiddleSnake(string[] a, string[] b, int offset, int n, int m, int maxD)
    {
        if (n == 0 && m == 0)
        {
            return [];
        }

        int max = n + m;
        var v = new int[(2 * max) + 2];
        var trace = new List<int[]>();
        int found = -1;
        for (int d = 0; d <= maxD; d++)
        {
            // Only the diagonals -d..d can be read when backtracking from step d (memory O(D^2) instead of O(D(N+M))).
            trace.Add(v.AsSpan(max - d, (2 * d) + 1).ToArray());
            for (int k = -d; k <= d; k += 2)
            {
                int x = k == -d || (k != d && v[max + k - 1] < v[max + k + 1]) ? v[max + k + 1] : v[max + k - 1] + 1;
                int y = x - k;
                while (x < n && y < m && a[offset + x] == b[offset + y])
                {
                    x++;
                    y++;
                }

                v[max + k] = x;
                if (x >= n && y >= m)
                {
                    found = d;
                    break;
                }
            }

            if (found >= 0)
            {
                break;
            }
        }

        if (found < 0)
        {
            return null;
        }

        // Backtrack through the saved frontiers.
        var reversed = new List<(DiffKind, int?, int?)>();
        int cx = n, cy = m;
        for (int d = found; d > 0; d--)
        {
            int[] previous = trace[d];
            int k = cx - cy;
            int prevK = k == -d || (k != d && previous[d + k - 1] < previous[d + k + 1]) ? k + 1 : k - 1;
            int prevX = previous[d + prevK];
            int prevY = prevX - prevK;
            while (cx > prevX && cy > prevY)
            {
                reversed.Add((DiffKind.Unchanged, offset + cx - 1, offset + cy - 1));
                cx--;
                cy--;
            }

            if (cx == prevX)
            {
                reversed.Add((DiffKind.Added, null, offset + cy - 1));
            }
            else
            {
                reversed.Add((DiffKind.Removed, offset + cx - 1, null));
            }

            cx = prevX;
            cy = prevY;
        }

        while (cx > 0 && cy > 0)
        {
            reversed.Add((DiffKind.Unchanged, offset + cx - 1, offset + cy - 1));
            cx--;
            cy--;
        }

        reversed.Reverse();
        return reversed;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"\s*\S+")]
    private static partial Regex TokenRegex();

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex WordRegex();
}
