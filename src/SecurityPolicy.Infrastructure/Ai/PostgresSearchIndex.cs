using System.Globalization;
using System.Text;
using Npgsql;
using NpgsqlTypes;
using Pgvector;
using SecurityPolicy.Application.Retrieval;

namespace SecurityPolicy.Infrastructure.Ai;

/// <summary>
/// PostgreSQL search primitives. Every statement is restricted to the authorized result ids passed in
/// (<c>"ResultId" = ANY(@results)</c>), so the access decision made by the application is enforced inside the query
/// itself — no unfiltered top-k is ever fetched and filtered afterwards.
/// </summary>
public sealed class PostgresSearchIndex(NpgsqlDataSource dataSource) : ISearchIndex
{
    /// <summary>Expression of the stored, generated "SearchVector" column of DocumentChunks (created by the Phase 4 migration; GIN-indexed).</summary>
    public const string SearchVectorExpression = "to_tsvector('english'::regconfig, \"Text\") || to_tsvector('arabic'::regconfig, \"Text\")";

    public async Task<int> CountEmbeddedAsync(Guid[] resultIds, string space, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = dataSource.CreateCommand(
            """SELECT count(*) FROM "ChunkEmbeddings" WHERE "EmbeddingSpace" = @space AND "ResultId" = ANY(@results)""");
        command.Parameters.AddWithValue("space", space);
        command.Parameters.AddWithValue("results", resultIds);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    public async Task<SemanticSearchResult> SemanticAsync(Guid[] resultIds, string space, float[] query, int limit, bool exact, int efSearch,
        CancellationToken cancellationToken)
    {
        var vector = new Vector(query);
        if (!exact && await HnswIndexExistsAsync(space, cancellationToken))
        {
            List<ScoredChunk> approximate = await ApproximateAsync(resultIds, space, vector, query.Length, limit, efSearch, cancellationToken);
            if (approximate.Count >= limit)
            {
                return new SemanticSearchResult(approximate, SemanticStrategy.Approximate);
            }

            // Filtered approximate search can return too few authorized rows; exact search guarantees recall.
            return new SemanticSearchResult(await ExactAsync(resultIds, space, vector, limit, cancellationToken), SemanticStrategy.ApproximateWithExactFallback);
        }

        return new SemanticSearchResult(await ExactAsync(resultIds, space, vector, limit, cancellationToken), SemanticStrategy.Exact);
    }

    private async Task<List<ScoredChunk>> ExactAsync(Guid[] resultIds, string space, Vector vector, int limit, CancellationToken cancellationToken)
    {
        // The plain column (not the per-space cast expression) cannot use the HNSW index: this is an exact scan of
        // the authorized vectors only.
        await using NpgsqlCommand command = dataSource.CreateCommand("""
            SELECT "ChunkId", 1 - ("Vector" <=> @q) AS similarity
              FROM "ChunkEmbeddings"
             WHERE "EmbeddingSpace" = @space AND "ResultId" = ANY(@results)
             ORDER BY "Vector" <=> @q, "ChunkId"
             LIMIT @limit
            """);
        command.Parameters.AddWithValue("q", vector);
        command.Parameters.AddWithValue("space", space);
        command.Parameters.AddWithValue("results", resultIds);
        command.Parameters.AddWithValue("limit", limit);
        return await ReadAsync(command, cancellationToken);
    }

    private async Task<List<ScoredChunk>> ApproximateAsync(Guid[] resultIds, string space, Vector vector, int dimensions, int limit, int efSearch,
        CancellationToken cancellationToken)
    {
        string dims = dimensions.ToString(CultureInfo.InvariantCulture);
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var settings = new NpgsqlCommand(
            $"SET LOCAL hnsw.ef_search = {Math.Clamp(efSearch, 10, 1000).ToString(CultureInfo.InvariantCulture)}; SET LOCAL hnsw.iterative_scan = relaxed_order;",
            connection, transaction))
        {
            await settings.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var command = new NpgsqlCommand($"""
            SELECT "ChunkId", 1 - (("Vector"::vector({dims})) <=> @q::vector({dims})) AS similarity
              FROM "ChunkEmbeddings"
             WHERE "EmbeddingSpace" = @space AND "ResultId" = ANY(@results)
             ORDER BY ("Vector"::vector({dims})) <=> @q::vector({dims})
             LIMIT @limit
            """, connection, transaction);
        command.Parameters.AddWithValue("q", vector);
        command.Parameters.AddWithValue("space", space);
        command.Parameters.AddWithValue("results", resultIds);
        command.Parameters.AddWithValue("limit", limit);
        List<ScoredChunk> hits = await ReadAsync(command, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        // Iterative scans in relaxed order may return slightly out-of-order rows.
        return hits.OrderByDescending(h => h.Score).ThenBy(h => h.ChunkId).ToList();
    }

    private async Task<bool> HnswIndexExistsAsync(string space, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = dataSource.CreateCommand(
            """SELECT EXISTS (SELECT 1 FROM pg_indexes WHERE tablename = 'ChunkEmbeddings' AND indexname = @name)""");
        command.Parameters.AddWithValue("name", HnswIndexName(space));
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>Name of the partial HNSW index for one embedding space (letters, digits and underscores only).</summary>
    public static string HnswIndexName(string space)
    {
        var builder = new StringBuilder("IX_ChunkEmbeddings_Hnsw_");
        foreach (char c in space)
        {
            builder.Append(char.IsAsciiLetterOrDigit(c) ? char.ToLowerInvariant(c) : '_');
        }

        return builder.Length <= 63 ? builder.ToString() : builder.ToString()[..63];
    }

    public async Task<IReadOnlyList<ScoredChunk>> LexicalAsync(Guid[] resultIds, IReadOnlyList<string> terms, int limit, CancellationToken cancellationToken)
    {
        // Terms contain only letters and digits (QueryAnalyzer), quoted so they are lexemes, never operators. Each
        // script goes through its own configuration so that language's stop words and stemming apply (English stop
        // words passed to the Arabic configuration would otherwise match almost every chunk).
        List<string> valid = terms.Where(t => t.All(char.IsLetterOrDigit)).ToList();
        string latin = string.Join(" | ", valid.Where(t => !t.Any(IsArabicLetter)).Select(t => $"'{t}'"));
        string arabic = string.Join(" | ", valid.Where(t => t.Any(IsArabicLetter)).Select(t => $"'{t}'"));
        if (latin.Length == 0 && arabic.Length == 0)
        {
            return [];
        }

        await using NpgsqlCommand command = dataSource.CreateCommand($"""
            SELECT c."Id", ts_rank(c."SearchVector", x.q, 1) AS rank
              FROM "DocumentChunks" c,
                   (SELECT to_tsquery('english'::regconfig, @latin) || to_tsquery('arabic'::regconfig, @arabic) AS q) x
             WHERE c."ResultId" = ANY(@results)
               AND numnode(x.q) > 0
               AND c."SearchVector" @@ x.q
             ORDER BY rank DESC, c."Id"
             LIMIT @limit
            """);
        command.Parameters.AddWithValue("latin", latin);
        command.Parameters.AddWithValue("arabic", arabic);
        command.Parameters.AddWithValue("results", resultIds);
        command.Parameters.AddWithValue("limit", limit);
        return await ReadAsync(command, cancellationToken);
    }

    public async Task<IReadOnlyList<ScoredChunk>> IdentifierAsync(Guid[] resultIds, QueryIdentifier identifier, int limit, CancellationToken cancellationToken)
    {
        // Strength, strongest first: the chunk's own section is the identifier's section (3.0); an enhancement defined
        // inside its parent control, e.g. "(3) …" under "AC-2 …" (2.8); the identifier's section is an ancestor (2.0);
        // the identifier is only mentioned in the text, e.g. in tables or cross-references (1.0 + up to 0.5 for repeats).
        await using NpgsqlCommand command = dataSource.CreateCommand("""
            SELECT c."Id",
                   CASE
                     WHEN @heading IS NOT NULL AND c."SectionHeading" ~ @heading THEN 3.0
                     WHEN @parent IS NOT NULL AND EXISTS (SELECT 1 FROM unnest(c."HeadingPath") h WHERE h ~ @parent)
                          AND c."Text" ~ @structural THEN 2.8
                     WHEN @heading IS NOT NULL AND EXISTS (SELECT 1 FROM unnest(c."HeadingPath") h WHERE h ~ @heading) THEN 2.0
                     ELSE 1.0 + LEAST((SELECT count(*) FROM regexp_matches(c."Text", @text, 'g')), 5) * 0.1
                   END AS score,
                   CASE
                     WHEN @heading IS NOT NULL AND EXISTS (SELECT 1 FROM unnest(c."HeadingPath") h WHERE h ~ @heading) THEN 'section'
                     WHEN @parent IS NOT NULL AND EXISTS (SELECT 1 FROM unnest(c."HeadingPath") h WHERE h ~ @parent)
                          AND c."Text" ~ @structural THEN 'definition in parent control'
                     ELSE 'text'
                   END AS detail
              FROM "DocumentChunks" c
             WHERE c."ResultId" = ANY(@results)
               AND (c."Text" ~ @text
                    OR (@heading IS NOT NULL AND EXISTS (SELECT 1 FROM unnest(c."HeadingPath") h WHERE h ~ @heading))
                    OR (@parent IS NOT NULL AND EXISTS (SELECT 1 FROM unnest(c."HeadingPath") h WHERE h ~ @parent)
                        AND c."Text" ~ @structural))
             ORDER BY score DESC, c."ChunkIndex", c."Id"
             LIMIT @limit
            """);
        command.Parameters.AddWithValue("text", identifier.TextPattern);
        command.Parameters.Add(new NpgsqlParameter("heading", NpgsqlDbType.Text) { Value = (object?)identifier.HeadingPattern ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("structural", NpgsqlDbType.Text) { Value = (object?)identifier.StructuralTextPattern ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("parent", NpgsqlDbType.Text) { Value = (object?)identifier.ParentHeadingPattern ?? DBNull.Value });
        command.Parameters.AddWithValue("results", resultIds);
        command.Parameters.AddWithValue("limit", limit);
        var hits = new List<ScoredChunk>();
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            hits.Add(new ScoredChunk(reader.GetGuid(0), Convert.ToDouble(reader.GetValue(1), CultureInfo.InvariantCulture), reader.GetString(2)));
        }

        return hits;
    }

    private static bool IsArabicLetter(char c) => c is >= (char)0x0600 and <= (char)0x06FF or >= (char)0x0750 and <= (char)0x077F;

    private static async Task<List<ScoredChunk>> ReadAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var hits = new List<ScoredChunk>();
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            hits.Add(new ScoredChunk(reader.GetGuid(0), Convert.ToDouble(reader.GetValue(1), CultureInfo.InvariantCulture)));
        }

        return hits;
    }
}
