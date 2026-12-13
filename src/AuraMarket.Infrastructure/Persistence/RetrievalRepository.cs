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
/// Read-only PostgreSQL + pgvector implementation of <see cref="IRetrievalRepository"/>
/// querying strictly <c>policy_chunks</c> joined to <c>active_policy_versions</c>.
/// </summary>
public sealed class RetrievalRepository : IRetrievalRepository
{
    private readonly AuraMarketDbContext _db;
    private readonly RetrievalOptions _options;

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

        if (!HasNonZeroMagnitude(queryVector))
        {
            throw new ArgumentException("Query vector must contain at least one non-zero coordinate.", nameof(queryVector));
        }

        var vectorLiteral = VectorLiteralFormatter.Format(queryVector);
        var normalizedMerchantId = string.IsNullOrWhiteSpace(merchantId) ? null : merchantId.Trim();

        return await ExecuteWithConnectionAsync(async (conn, tx, token) =>
        {
            const string sql = """
                SELECT c.id,
                       v.policy_id,
                       v.merchant_id,
                       v.policy_type,
                       v.version_id,
                       v.version_number,
                       v.approved_at,
                       v.approved_by,
                       c.chunk_no,
                       c.content,
                       (1.0 - (c.embedding <=> CAST(@queryVector AS vector))) AS score
                FROM policy_chunks c
                JOIN active_policy_versions v ON v.version_id = c.version_id
                WHERE (@merchantId IS NULL OR v.merchant_id = @merchantId)
                  AND (1.0 - (c.embedding <=> CAST(@queryVector AS vector))) >= @minCosineSimilarity
                ORDER BY c.embedding <=> CAST(@queryVector AS vector) ASC
                LIMIT @topK;
                """;

            await using var cmd = new NpgsqlCommand(sql, conn, tx);
            cmd.Parameters.Add("queryVector", NpgsqlDbType.Text).Value = vectorLiteral;
            cmd.Parameters.Add("merchantId", NpgsqlDbType.Text).Value = (object?)normalizedMerchantId ?? DBNull.Value;
            cmd.Parameters.Add("minCosineSimilarity", NpgsqlDbType.Double).Value = _options.MinCosineSimilarity;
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
