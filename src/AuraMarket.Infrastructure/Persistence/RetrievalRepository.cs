using System.Data;
using AuraMarket.Contracts;
using AuraMarket.Retrieval.Abstractions;
using AuraMarket.Retrieval.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;

namespace AuraMarket.Infrastructure.Persistence;

/// <summary>
/// Read-only PostgreSQL + pgvector + FTS hybrid implementation of <see cref="IRetrievalRepository"/>
/// querying strictly <c>policy_chunks</c> joined to <c>active_policy_versions</c> with RRF fusion.
/// </summary>
public sealed class RetrievalRepository : IRetrievalRepository
{
    private readonly AuraMarketDbContext _db;
    private readonly RetrievalOptions _options;
    private readonly string _fallbackUnitVectorLiteral;

    public RetrievalRepository(AuraMarketDbContext db, RetrievalOptions? options = null)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _options = options ?? new RetrievalOptions();

        if (_options.ExpectedDimensions <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "ExpectedDimensions must be positive.");
        }

        if (!double.IsFinite(_options.MinCosineSimilarity) ||
            _options.MinCosineSimilarity < 0.0 ||
            _options.MinCosineSimilarity > 1.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "MinCosineSimilarity must be between 0.0 and 1.0.");
        }

        var fallback = new float[_options.ExpectedDimensions];
        fallback[0] = 1f;
        _fallbackUnitVectorLiteral = VectorLiteralFormatter.Format(fallback);
    }

    public async Task<IReadOnlySet<Guid>> GetActiveVersionIdsAsync(
        IEnumerable<Guid> versionIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(versionIds);

        var ids = versionIds
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToArray();

        if (ids.Length == 0)
        {
            return new HashSet<Guid>();
        }

        return await ExecuteWithConnectionAsync(async (conn, tx, token) =>
        {
            const string sql = """
                SELECT version_id
                FROM active_policy_versions
                WHERE version_id = ANY(@ids);
                """;

            await using var cmd = new NpgsqlCommand(sql, conn, tx);
            cmd.Parameters.Add("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid).Value = ids;

            var activeIds = new HashSet<Guid>();
            await using var reader = await cmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                activeIds.Add(reader.GetGuid(0));
            }

            return (IReadOnlySet<Guid>)activeIds;
        }, ct);
    }

    public async Task<IReadOnlyList<RetrievedChunk>> SearchActiveChunksAsync(
        float[] queryVector,
        string? rawQuery,
        string? merchantId,
        int topK,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(queryVector);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(topK);

        if (queryVector.Length != _options.ExpectedDimensions)
        {
            throw new ArgumentException(
                $"Query vector length {queryVector.Length} does not match expected dimensions {_options.ExpectedDimensions}.",
                nameof(queryVector));
        }

        var hasVector = HasNonZeroMagnitude(queryVector);
        var vectorLiteral = hasVector
            ? VectorLiteralFormatter.Format(queryVector)
            : _fallbackUnitVectorLiteral;

        var sanitizedQuery = rawQuery?.Replace("\0", string.Empty, StringComparison.Ordinal);
        var normalizedRawQuery = string.IsNullOrWhiteSpace(sanitizedQuery) ? null : sanitizedQuery.Trim();
        var hasRawQuery = normalizedRawQuery is not null;

        if (!hasVector && !hasRawQuery)
        {
            return [];
        }

        var normalizedMerchantId = string.IsNullOrWhiteSpace(merchantId) ? null : merchantId.Trim();
        var candidateLimit = (int)Math.Min((long)topK * 2L, int.MaxValue);

        return await ExecuteWithConnectionAsync(async (conn, tx, token) =>
        {
            const string sql = """
                WITH tsq AS (
                    SELECT NULLIF(string_agg('(' || q::text || ')', ' | '), '')::tsquery AS query
                    FROM (
                        SELECT plainto_tsquery('english', tok) AS q
                        FROM regexp_split_to_table(btrim(@rawQuery), '\s+') AS tok
                        WHERE tok <> ''
                    ) terms
                    WHERE q::text <> ''
                ),
                vec AS (
                    SELECT c.id AS chunk_id,
                           v.policy_id,
                           v.merchant_id,
                           v.policy_type,
                           v.version_id,
                           v.version_number,
                           v.approved_at,
                           v.approved_by,
                           c.chunk_no,
                           c.content,
                           ROW_NUMBER() OVER (
                               ORDER BY (c.embedding <=> CAST(@queryVector AS vector)) ASC,
                                        c.version_id ASC,
                                        c.chunk_no ASC
                           ) AS rk
                    FROM policy_chunks c
                    JOIN active_policy_versions v ON v.version_id = c.version_id
                    WHERE @hasVector
                      AND (@merchantId IS NULL OR v.merchant_id = @merchantId)
                      AND (1.0 - (c.embedding <=> CAST(@queryVector AS vector))) >= @minCosineSimilarity
                    ORDER BY (c.embedding <=> CAST(@queryVector AS vector)) ASC,
                             c.version_id ASC,
                             c.chunk_no ASC
                    LIMIT @candidateLimit
                ),
                fts AS (
                    SELECT c.id AS chunk_id,
                           v.policy_id,
                           v.merchant_id,
                           v.policy_type,
                           v.version_id,
                           v.version_number,
                           v.approved_at,
                           v.approved_by,
                           c.chunk_no,
                           c.content,
                           ROW_NUMBER() OVER (
                               ORDER BY ts_rank(c.search_vector, tsq.query) DESC,
                                        c.version_id ASC,
                                        c.chunk_no ASC
                           ) AS rk
                    FROM policy_chunks c
                    JOIN active_policy_versions v ON v.version_id = c.version_id
                    CROSS JOIN tsq
                    WHERE @hasRawQuery
                      AND tsq.query IS NOT NULL
                      AND (@merchantId IS NULL OR v.merchant_id = @merchantId)
                      AND c.search_vector @@ tsq.query
                    ORDER BY ts_rank(c.search_vector, tsq.query) DESC,
                             c.version_id ASC,
                             c.chunk_no ASC
                    LIMIT @candidateLimit
                )
                SELECT COALESCE(vec.chunk_id, fts.chunk_id) AS id,
                       COALESCE(vec.policy_id, fts.policy_id) AS policy_id,
                       COALESCE(vec.merchant_id, fts.merchant_id) AS merchant_id,
                       COALESCE(vec.policy_type, fts.policy_type) AS policy_type,
                       COALESCE(vec.version_id, fts.version_id) AS version_id,
                       COALESCE(vec.version_number, fts.version_number) AS version_number,
                       COALESCE(vec.approved_at, fts.approved_at) AS approved_at,
                       COALESCE(vec.approved_by, fts.approved_by) AS approved_by,
                       COALESCE(vec.chunk_no, fts.chunk_no) AS chunk_no,
                       COALESCE(vec.content, fts.content) AS content,
                       (COALESCE(1.0 / (60.0 + vec.rk), 0.0) + COALESCE(1.0 / (60.0 + fts.rk), 0.0))::double precision AS rrf_score
                FROM vec
                FULL OUTER JOIN fts ON fts.chunk_id = vec.chunk_id
                ORDER BY rrf_score DESC,
                         COALESCE(vec.version_id, fts.version_id) ASC,
                         COALESCE(vec.chunk_no, fts.chunk_no) ASC
                LIMIT @topK;
                """;

            await using var cmd = new NpgsqlCommand(sql, conn, tx);
            cmd.Parameters.Add("hasVector", NpgsqlDbType.Boolean).Value = hasVector;
            cmd.Parameters.Add("queryVector", NpgsqlDbType.Text).Value = vectorLiteral;
            cmd.Parameters.Add("hasRawQuery", NpgsqlDbType.Boolean).Value = hasRawQuery;
            cmd.Parameters.Add("rawQuery", NpgsqlDbType.Text).Value = normalizedRawQuery ?? string.Empty;
            cmd.Parameters.Add("merchantId", NpgsqlDbType.Text).Value = (object?)normalizedMerchantId ?? DBNull.Value;
            cmd.Parameters.Add("minCosineSimilarity", NpgsqlDbType.Double).Value = _options.MinCosineSimilarity;
            cmd.Parameters.Add("candidateLimit", NpgsqlDbType.Integer).Value = candidateLimit;
            cmd.Parameters.Add("topK", NpgsqlDbType.Integer).Value = topK;

            var chunks = new List<RetrievedChunk>();
            await using var reader = await cmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                chunks.Add(new RetrievedChunk(
                    ChunkId: reader.GetGuid(0),
                    DocumentId: reader.GetGuid(1),
                    MerchantId: reader.GetString(2),
                    PolicyType: Enum.Parse<PolicyType>(reader.GetString(3), ignoreCase: false),
                    VersionId: reader.GetGuid(4),
                    VersionNumber: reader.GetInt32(5),
                    ApprovedAt: reader.IsDBNull(6)
                        ? DateTimeOffset.MinValue
                        : reader.GetFieldValue<DateTimeOffset>(6).ToUniversalTime(),
                    ApprovedBy: reader.IsDBNull(7) ? string.Empty : reader.GetString(7),
                    ChunkNo: reader.GetInt32(8),
                    Content: reader.GetString(9),
                    Score: reader.GetDouble(10)));
            }

            return (IReadOnlyList<RetrievedChunk>)chunks;
        }, ct);
    }

    public async Task<IReadOnlyList<string>> GetActiveMerchantsAsync(CancellationToken ct = default)
    {
        return await ExecuteWithConnectionAsync(async (conn, tx, token) =>
        {
            const string sql = """
                SELECT DISTINCT merchant_id
                FROM active_policy_versions
                ORDER BY merchant_id ASC;
                """;

            await using var cmd = new NpgsqlCommand(sql, conn, tx);
            var merchants = new List<string>();
            await using var reader = await cmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                merchants.Add(reader.GetString(0));
            }

            return (IReadOnlyList<string>)merchants;
        }, ct);
    }

    private async Task<T> ExecuteWithConnectionAsync<T>(
        Func<NpgsqlConnection, NpgsqlTransaction?, CancellationToken, Task<T>> action,
        CancellationToken ct)
    {
        var conn = (NpgsqlConnection)_db.Database.GetDbConnection();
        var shouldClose = conn.State != ConnectionState.Open;
        if (shouldClose)
        {
            await _db.Database.OpenConnectionAsync(ct);
        }

        try
        {
            var currentTx = _db.Database.CurrentTransaction?.GetDbTransaction() as NpgsqlTransaction;
            return await action(conn, currentTx, ct);
        }
        finally
        {
            if (shouldClose)
            {
                await _db.Database.CloseConnectionAsync();
            }
        }
    }

    private static bool HasNonZeroMagnitude(float[] vector)
    {
        for (var i = 0; i < vector.Length; i++)
        {
            if (vector[i] != 0f)
            {
                return true;
            }
        }

        return false;
    }
}
