using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SecurityPolicy.Domain.Processing;

namespace SecurityPolicy.Application.Processing;

/// <summary>Document facts used to give a chunk context. <see cref="SystemVersion"/> is the system-managed version.</summary>
public sealed record EmbeddingContext(
    string DocumentTitle,
    string? CategoryName,
    int SystemVersion,
    string? DeclaredIdentifier,
    string? DeclaredVersion);

/// <summary>
/// Builds the context-enriched text to embed for a chunk (Phase 4 contextual embeddings). The chunk's own text is
/// the source of truth for citations and is never changed; the embedding input is a short context header followed
/// by that exact text. It is derived on demand from the stored chunk, its result and the document, so nothing is
/// stored twice. Phase 4 should store <see cref="Hash"/> with each embedding to detect when the input changed
/// (e.g. the document was renamed or recategorised) and re-embed.
/// </summary>
public static class EmbeddingInput
{
    public const string HeaderSeparator = "\n\n";

    /// <summary>The context header (document, identifiers, category, versions, section path, table columns).</summary>
    public static string Header(EmbeddingContext context, IReadOnlyList<string> headingPath, ChunkStructure? structure, string? detectedTitle = null)
    {
        var lines = new List<string> { $"Document: {context.DocumentTitle}" };
        if (!string.IsNullOrWhiteSpace(context.DeclaredIdentifier))
        {
            lines.Add($"Document identifier: {context.DeclaredIdentifier}");
        }

        if (!string.IsNullOrWhiteSpace(context.CategoryName))
        {
            lines.Add($"Category: {context.CategoryName}");
        }

        lines.Add(string.IsNullOrWhiteSpace(context.DeclaredVersion)
            ? string.Create(CultureInfo.InvariantCulture, $"Version: {context.SystemVersion}")
            : string.Create(CultureInfo.InvariantCulture, $"Version: {context.SystemVersion} (the document states version {context.DeclaredVersion})"));

        IReadOnlyList<IReadOnlyList<string>> paths = structure is null
            ? [headingPath]
            : structure.Sections.Where(s => !s.IsOverlapOnly && s.HeadingPath.Count > 0).Select(s => s.HeadingPath).ToList();
        var sectionLines = paths
            .Select(p => string.Join(" > ", p.SkipWhile((heading, i) => i == 0 && IsTitle(heading, context.DocumentTitle, detectedTitle))))
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        // A parent path that a deeper covered path already contains adds nothing.
        sectionLines.RemoveAll(p => sectionLines.Any(other => other.Length > p.Length && other.StartsWith(p + " > ", StringComparison.Ordinal)));
        if (sectionLines.Count == 1)
        {
            lines.Add($"Section: {sectionLines[0]}");
        }
        else if (sectionLines.Count > 1)
        {
            lines.Add($"Sections: {string.Join("; ", sectionLines)}");
        }

        foreach (ChunkTable table in structure?.Tables ?? [])
        {
            if (!table.HeaderInChunk && !string.IsNullOrWhiteSpace(table.HeaderText))
            {
                lines.Add(string.Create(CultureInfo.InvariantCulture, $"Table {table.TableIndex} columns: {table.HeaderText}"));
            }
        }

        return string.Join('\n', lines);
    }

    /// <summary>The complete embedding input: header, a blank line, then the chunk text exactly as stored.</summary>
    public static string Build(EmbeddingContext context, DocumentChunk chunk, string? detectedTitle = null) =>
        Header(context, chunk.HeadingPath, chunk.Structure, detectedTitle) + HeaderSeparator + chunk.Text;

    /// <summary>SHA-256 of an embedding input, to store with the vector and detect stale embeddings.</summary>
    public static string Hash(string input) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));

    private static bool IsTitle(string heading, string documentTitle, string? detectedTitle) =>
        string.Equals(heading, documentTitle, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(heading, detectedTitle, StringComparison.OrdinalIgnoreCase);
}
