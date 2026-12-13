using AuraMarket.Contracts;
using AuraMarket.Governance.Abstractions;
using AuraMarket.Governance.Entities;
using AuraMarket.Ingestion.Abstractions;
using AuraMarket.Ingestion.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace AuraMarket.Infrastructure.Persistence;

/// <summary>
/// PostgreSQL + pgvector implementation of <see cref="IIngestionRepository"/> enforcing short outbox
/// leases, atomic chunk replacement + explicit-order activation, and dead-letter transitions.
/// </summary>
public sealed class IngestionRepository(
    AuraMarketDbContext db,
    IVersionActivationPort activationPort,
    int expectedDimensions = 384) : IIngestionRepository
{
    private const int MaxStoredErrorLength = 4000;

    private readonly AuraMarketDbContext _db = db ?? throw new ArgumentNullException(nameof(db));
    private readonly IVersionActivationPort _activationPort =
        activationPort ?? throw new ArgumentNullException(nameof(activationPort));
    private readonly int _expectedDimensions = expectedDimensions > 0
        ? expectedDimensions
        : throw new ArgumentOutOfRangeException(nameof(expectedDimensions), "Embedding dimensions must be positive.");

    public async Task<ClaimedOutboxItem?> ClaimNextOutboxItemAsync(
        TimeSpan lease,
        CancellationToken ct = default)
    {
        if (lease <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(lease), "Lease duration must be positive.");
        }

        var leaseToken = Guid.NewGuid();

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        var conn = (NpgsqlConnection)_db.Database.GetDbConnection();
        var npgsqlTx = (NpgsqlTransaction)tx.GetDbTransaction();

        try
        {
            ClaimedOutboxItem? item = null;

            await using (var cmd = new NpgsqlCommand(
                """
                WITH claimed AS (
                    SELECT id
                    FROM outbox_messages
                    WHERE processed_at IS NULL
                      AND (locked_until IS NULL OR locked_until <= now())
                      AND next_attempt_at <= now()
                    ORDER BY created_at, id
                    LIMIT 1
                    FOR UPDATE SKIP LOCKED
                )
                UPDATE outbox_messages o
                SET locked_until = now() + (@leaseSeconds * interval '1 second'),
                    lease_token = @leaseToken
                FROM claimed
                WHERE o.id = claimed.id
                RETURNING o.id, o.event_type, o.version_id, o.payload_json, o.attempts, o.created_at, o.lease_token;
                """,
                conn,
                npgsqlTx))
            {
                cmd.Parameters.AddWithValue("leaseSeconds", lease.TotalSeconds);
                cmd.Parameters.AddWithValue("leaseToken", leaseToken);

                await using var reader = await cmd.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct))
                {
                    item = new ClaimedOutboxItem(
                        OutboxId: reader.GetGuid(0),
                        EventType: reader.GetString(1),
                        VersionId: reader.GetGuid(2),
                        PayloadJson: reader.GetString(3),
                        Attempts: reader.GetInt32(4),
                        CreatedAt: reader.GetFieldValue<DateTimeOffset>(5),
                        LeaseToken: reader.GetGuid(6));
                }
            }

            await tx.CommitAsync(ct);
            return item;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<VersionIndexingSnapshot?> GetVersionForIndexingAsync(
        Guid versionId,
        CancellationToken ct = default)
    {
        return await _db.PolicyVersions
            .AsNoTracking()
            .Where(v => v.Id == versionId)
            .Select(v => new VersionIndexingSnapshot(
                v.Id,
                v.PolicyId,
                v.State,
                v.Content,
                v.ApprovedAt))
            .FirstOrDefaultAsync(ct);
    }

    public async Task MarkOutboxProcessedAsync(
        Guid outboxId,
        Guid leaseToken,
        CancellationToken ct = default)
    {
        if (outboxId == Guid.Empty || leaseToken == Guid.Empty)
        {
            return;
        }

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        var conn = (NpgsqlConnection)_db.Database.GetDbConnection();
        var npgsqlTx = (NpgsqlTransaction)tx.GetDbTransaction();

        try
        {
            await MarkOutboxProcessedWithLeaseAsync(
                conn,
                npgsqlTx,
                outboxId,
                leaseToken,
                clearLastError: false,
                ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<ActivationOutcome> ReplaceChunksAndActivateTransactionAsync(
        Guid versionId,
        Guid outboxId,
        Guid leaseToken,
        IReadOnlyList<PolicyChunk> chunks,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        if (chunks.Count == 0)
        {
            throw new ArgumentException("At least one chunk is required for activation.", nameof(chunks));
        }

        var validatedChunks = new List<(Guid Id, int ChunkNo, string Content, string VectorLiteral)>(chunks.Count);
        var seenChunkNos = new HashSet<int>();
        foreach (var chunk in chunks)
        {
            if (chunk.VersionId != Guid.Empty && chunk.VersionId != versionId)
            {
                throw new ArgumentException(
                    $"Chunk {chunk.ChunkNo} belongs to version '{chunk.VersionId}', expected '{versionId}'.",
                    nameof(chunks));
            }

            if (chunk.ChunkNo <= 0)
            {
                throw new ArgumentException($"ChunkNo must be positive, got {chunk.ChunkNo}.", nameof(chunks));
            }

            if (!seenChunkNos.Add(chunk.ChunkNo))
            {
                throw new ArgumentException($"Duplicate ChunkNo {chunk.ChunkNo} in chunks payload.", nameof(chunks));
            }

            if (string.IsNullOrWhiteSpace(chunk.Content))
            {
                throw new ArgumentException($"Chunk {chunk.ChunkNo} content must not be empty.", nameof(chunks));
            }

            var coords = chunk.Embedding.Memory.Span;
            if (coords.Length != _expectedDimensions)
            {
                throw new InvalidOperationException(
                    $"Chunk {chunk.ChunkNo} embedding length {coords.Length} does not match configured dimensions {_expectedDimensions}.");
            }

            validatedChunks.Add((
                chunk.Id == Guid.Empty ? Guid.NewGuid() : chunk.Id,
                chunk.ChunkNo,
                chunk.Content,
                VectorLiteralFormatter.Format(coords)));
        }

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        var conn = (NpgsqlConnection)_db.Database.GetDbConnection();
        var npgsqlTx = (NpgsqlTransaction)tx.GetDbTransaction();

        try
        {
            // 1. Canonical lock order: lock policy_versions (@v2) first, then outbox_messages (@outboxId).
            var versionFound = false;
            Guid policyId = Guid.Empty;
            PolicyState currentState = default;
            DateTimeOffset? approvedAt = null;

            await using (var selectVersionCmd = new NpgsqlCommand(
                """
                SELECT policy_id, state, approved_at
                FROM policy_versions
                WHERE id = @v2
                FOR UPDATE;
                """,
                conn,
                npgsqlTx))
            {
                selectVersionCmd.Parameters.AddWithValue("v2", versionId);
                await using var reader = await selectVersionCmd.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct))
                {
                    versionFound = true;
                    policyId = reader.GetGuid(0);
                    currentState = Enum.Parse<PolicyState>(reader.GetString(1), ignoreCase: false);
                    approvedAt = reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2);
                }
            }

            // 2. Lock outbox row and verify processed_at & lease_token ownership before mutating anything.
            if (outboxId == Guid.Empty || leaseToken == Guid.Empty)
            {
                await tx.CommitAsync(ct);
                return ActivationOutcome.LeaseLost;
            }

            DateTimeOffset? processedAt;
            Guid? currentLeaseToken;

            await using (var selectOutboxCmd = new NpgsqlCommand(
                """
                SELECT processed_at, lease_token
                FROM outbox_messages
                WHERE id = @outboxId
                FOR UPDATE;
                """,
                conn,
                npgsqlTx))
            {
                selectOutboxCmd.Parameters.AddWithValue("outboxId", outboxId);
                await using var reader = await selectOutboxCmd.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct))
                {
                    await reader.DisposeAsync();
                    await tx.CommitAsync(ct);
                    return ActivationOutcome.LeaseLost;
                }

                processedAt = reader.IsDBNull(0) ? null : reader.GetFieldValue<DateTimeOffset>(0);
                currentLeaseToken = reader.IsDBNull(1) ? null : reader.GetGuid(1);
            }

            if (processedAt is not null)
            {
                await tx.CommitAsync(ct);
                return ActivationOutcome.AlreadyProcessed;
            }

            if (currentLeaseToken != leaseToken)
            {
                await tx.CommitAsync(ct);
                return ActivationOutcome.LeaseLost;
            }

            if (!versionFound)
            {
                await MarkOutboxProcessedWithLeaseAsync(
                    conn,
                    npgsqlTx,
                    outboxId,
                    leaseToken,
                    clearLastError: true,
                    ct);
                await tx.CommitAsync(ct);
                return ActivationOutcome.SkippedNonApproved;
            }

            // 3. Idempotent short-circuit if already Active (e.g. duplicate outbox delivery).
            if (currentState == PolicyState.Active)
            {
                await MarkOutboxProcessedWithLeaseAsync(
                    conn,
                    npgsqlTx,
                    outboxId,
                    leaseToken,
                    clearLastError: true,
                    ct);
                await tx.CommitAsync(ct);
                return ActivationOutcome.AlreadyActive;
            }

            // 4. Only ApprovedIndexing versions with an approval timestamp may be indexed/activated.
            if (currentState != PolicyState.ApprovedIndexing || approvedAt is null)
            {
                await MarkOutboxProcessedWithLeaseAsync(
                    conn,
                    npgsqlTx,
                    outboxId,
                    leaseToken,
                    clearLastError: true,
                    ct);
                await tx.CommitAsync(ct);
                return ActivationOutcome.SkippedNonApproved;
            }

            // 5. Lock any existing Active version (if present) and validate transitions via Governance port.
            (Guid ActiveId, PolicyState ActiveState)? previousActive = null;
            await using (var selectActiveCmd = new NpgsqlCommand(
                """
                SELECT id, state
                FROM policy_versions
                WHERE policy_id = @policyId
                  AND state = 'Active'
                  AND id <> @v2
                FOR UPDATE;
                """,
                conn,
                npgsqlTx))
            {
                selectActiveCmd.Parameters.AddWithValue("policyId", policyId);
                selectActiveCmd.Parameters.AddWithValue("v2", versionId);
                await using var reader = await selectActiveCmd.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct))
                {
                    previousActive = (
                        reader.GetGuid(0),
                        Enum.Parse<PolicyState>(reader.GetString(1), ignoreCase: false));
                }
            }

            var auditEvents = new List<PolicyAuditEvent>(2);
            if (previousActive is { } active)
            {
                auditEvents.Add(_activationPort.TransitionToSuperseded(
                    policyId,
                    active.ActiveId,
                    active.ActiveState,
                    versionId));
            }

            auditEvents.Add(_activationPort.TransitionToActive(policyId, versionId, currentState));

            // 6. Replace chunks atomically inside this transaction.
            await using (var deleteChunksCmd = new NpgsqlCommand(
                "DELETE FROM policy_chunks WHERE version_id = @v2;",
                conn,
                npgsqlTx))
            {
                deleteChunksCmd.Parameters.AddWithValue("v2", versionId);
                await deleteChunksCmd.ExecuteNonQueryAsync(ct);
            }

            await using (var insertChunkCmd = new NpgsqlCommand(
                """
                INSERT INTO policy_chunks (id, version_id, chunk_no, content, embedding, created_at)
                VALUES (@id, @v2, @chunkNo, @content, CAST(@embedding AS vector), now());
                """,
                conn,
                npgsqlTx))
            {
                var pId = insertChunkCmd.Parameters.Add("id", NpgsqlTypes.NpgsqlDbType.Uuid);
                var pVersionId = insertChunkCmd.Parameters.Add("v2", NpgsqlTypes.NpgsqlDbType.Uuid);
                var pChunkNo = insertChunkCmd.Parameters.Add("chunkNo", NpgsqlTypes.NpgsqlDbType.Integer);
                var pContent = insertChunkCmd.Parameters.Add("content", NpgsqlTypes.NpgsqlDbType.Text);
                var pEmbedding = insertChunkCmd.Parameters.Add("embedding", NpgsqlTypes.NpgsqlDbType.Text);

                pVersionId.Value = versionId;

                foreach (var chunk in validatedChunks)
                {
                    pId.Value = chunk.Id;
                    pChunkNo.Value = chunk.ChunkNo;
                    pContent.Value = chunk.Content;
                    pEmbedding.Value = chunk.VectorLiteral;
                    await insertChunkCmd.ExecuteNonQueryAsync(ct);
                }
            }

            // 7. Supersede previous Active version BEFORE activating v2 (non-deferrable partial unique index).
            await using (var supersedeCmd = new NpgsqlCommand(
                """
                UPDATE policy_versions
                SET state = 'Superseded'
                WHERE policy_id = @policyId
                  AND state = 'Active'
                  AND id <> @v2;
                """,
                conn,
                npgsqlTx))
            {
                supersedeCmd.Parameters.AddWithValue("policyId", policyId);
                supersedeCmd.Parameters.AddWithValue("v2", versionId);
                await supersedeCmd.ExecuteNonQueryAsync(ct);
            }

            // 8. Activate v2 with DB-generated activated_at, preserving approved_at untouched.
            await using (var activateCmd = new NpgsqlCommand(
                """
                UPDATE policy_versions
                SET state = 'Active',
                    activated_at = now()
                WHERE id = @v2
                  AND state = 'ApprovedIndexing';
                """,
                conn,
                npgsqlTx))
            {
                activateCmd.Parameters.AddWithValue("v2", versionId);
                var affected = await activateCmd.ExecuteNonQueryAsync(ct);
                if (affected != 1)
                {
                    throw new InvalidOperationException(
                        $"Expected to activate exactly 1 policy_versions row for '{versionId}', but updated {affected}.");
                }
            }

            // 9. Append Governance audit rows and mark outbox message processed (clearing prior transient error).
            await InsertAuditEventsAsync(conn, npgsqlTx, auditEvents, ct);
            var outboxAffected = await MarkOutboxProcessedWithLeaseAsync(
                conn,
                npgsqlTx,
                outboxId,
                leaseToken,
                clearLastError: true,
                ct);
            if (outboxAffected != 1)
            {
                throw new InvalidOperationException(
                    $"Expected to mark outbox '{outboxId}' processed with lease '{leaseToken}', but updated {outboxAffected} rows.");
            }

            await tx.CommitAsync(ct);
            return ActivationOutcome.Activated;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task MarkOutboxFailedOrDeadLetterAsync(
        Guid outboxId,
        Guid versionId,
        Guid leaseToken,
        string error,
        TimeSpan backoff,
        int maxAttempts,
        bool forceDeadLetter,
        CancellationToken ct = default)
    {
        if (maxAttempts <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAttempts), "Max attempts must be positive.");
        }

        if (backoff < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(backoff), "Backoff must not be negative.");
        }

        if (outboxId == Guid.Empty || leaseToken == Guid.Empty)
        {
            return;
        }

        var normalizedError = NormalizeError(error);

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        var conn = (NpgsqlConnection)_db.Database.GetDbConnection();
        var npgsqlTx = (NpgsqlTransaction)tx.GetDbTransaction();

        try
        {
            // Canonical lock order: policy_versions (@v2) -> outbox_messages (@outboxId)
            // matches ReplaceChunksAndActivateTransactionAsync to prevent 40P01 deadlocks.
            Guid policyId = Guid.Empty;
            PolicyState? versionState = null;

            if (versionId != Guid.Empty)
            {
                await using var selectVersionCmd = new NpgsqlCommand(
                    """
                    SELECT policy_id, state
                    FROM policy_versions
                    WHERE id = @v2
                    FOR UPDATE;
                    """,
                    conn,
                    npgsqlTx);
                selectVersionCmd.Parameters.AddWithValue("v2", versionId);
                await using var reader = await selectVersionCmd.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct))
                {
                    policyId = reader.GetGuid(0);
                    versionState = Enum.Parse<PolicyState>(reader.GetString(1), ignoreCase: false);
                }
            }

            int currentAttempts;
            DateTimeOffset? processedAt;
            Guid? currentLeaseToken;

            await using (var selectOutboxCmd = new NpgsqlCommand(
                """
                SELECT attempts, processed_at, lease_token
                FROM outbox_messages
                WHERE id = @outboxId
                FOR UPDATE;
                """,
                conn,
                npgsqlTx))
            {
                selectOutboxCmd.Parameters.AddWithValue("outboxId", outboxId);
                await using var reader = await selectOutboxCmd.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct))
                {
                    await reader.DisposeAsync();
                    await tx.CommitAsync(ct);
                    return;
                }

                currentAttempts = reader.GetInt32(0);
                processedAt = reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1);
                currentLeaseToken = reader.IsDBNull(2) ? null : reader.GetGuid(2);
            }

            if (processedAt is not null || currentLeaseToken != leaseToken)
            {
                await tx.CommitAsync(ct);
                return;
            }

            var newAttempts = currentAttempts + 1;
            var shouldDeadLetter = forceDeadLetter || newAttempts >= maxAttempts;

            if (!shouldDeadLetter)
            {
                await using var retryCmd = new NpgsqlCommand(
                    """
                    UPDATE outbox_messages
                    SET attempts = @attempts,
                        locked_until = NULL,
                        lease_token = NULL,
                        last_error = @error,
                        next_attempt_at = now() + (@backoffSeconds * interval '1 second')
                    WHERE id = @outboxId
                      AND processed_at IS NULL
                      AND lease_token = @leaseToken;
                    """,
                    conn,
                    npgsqlTx);
                retryCmd.Parameters.AddWithValue("attempts", newAttempts);
                retryCmd.Parameters.AddWithValue("error", normalizedError);
                retryCmd.Parameters.AddWithValue("backoffSeconds", backoff.TotalSeconds);
                retryCmd.Parameters.AddWithValue("outboxId", outboxId);
                retryCmd.Parameters.AddWithValue("leaseToken", leaseToken);
                await retryCmd.ExecuteNonQueryAsync(ct);

                await tx.CommitAsync(ct);
                return;
            }

            await using (var deadLetterOutboxCmd = new NpgsqlCommand(
                """
                UPDATE outbox_messages
                SET attempts = @attempts,
                    locked_until = NULL,
                    lease_token = NULL,
                    last_error = @error,
                    processed_at = now()
                WHERE id = @outboxId
                  AND processed_at IS NULL
                  AND lease_token = @leaseToken;
                """,
                conn,
                npgsqlTx))
            {
                deadLetterOutboxCmd.Parameters.AddWithValue("attempts", newAttempts);
                deadLetterOutboxCmd.Parameters.AddWithValue("error", normalizedError);
                deadLetterOutboxCmd.Parameters.AddWithValue("outboxId", outboxId);
                deadLetterOutboxCmd.Parameters.AddWithValue("leaseToken", leaseToken);
                await deadLetterOutboxCmd.ExecuteNonQueryAsync(ct);
            }

            if (versionState == PolicyState.ApprovedIndexing)
            {
                var audit = _activationPort.TransitionToIndexingFailed(
                    policyId,
                    versionId,
                    versionState.Value,
                    normalizedError);

                await using (var deleteChunksCmd = new NpgsqlCommand(
                    "DELETE FROM policy_chunks WHERE version_id = @v2;",
                    conn,
                    npgsqlTx))
                {
                    deleteChunksCmd.Parameters.AddWithValue("v2", versionId);
                    await deleteChunksCmd.ExecuteNonQueryAsync(ct);
                }

                await using (var failVersionCmd = new NpgsqlCommand(
                    """
                    UPDATE policy_versions
                    SET state = 'IndexingFailed'
                    WHERE id = @v2
                      AND state = 'ApprovedIndexing';
                    """,
                    conn,
                    npgsqlTx))
                {
                    failVersionCmd.Parameters.AddWithValue("v2", versionId);
                    var affected = await failVersionCmd.ExecuteNonQueryAsync(ct);
                    if (affected != 1)
                    {
                        throw new InvalidOperationException(
                            $"Expected to mark version '{versionId}' as IndexingFailed, but updated {affected} rows.");
                    }
                }

                await InsertAuditEventsAsync(conn, npgsqlTx, [audit], ct);
            }

            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private static async Task<int> MarkOutboxProcessedWithLeaseAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid outboxId,
        Guid leaseToken,
        bool clearLastError,
        CancellationToken ct)
    {
        if (outboxId == Guid.Empty || leaseToken == Guid.Empty)
        {
            return 0;
        }

        var sql = clearLastError
            ? """
              UPDATE outbox_messages
              SET processed_at = now(),
                  locked_until = NULL,
                  lease_token = NULL,
                  last_error = NULL
              WHERE id = @outboxId
                AND processed_at IS NULL
                AND lease_token = @leaseToken;
              """
            : """
              UPDATE outbox_messages
              SET processed_at = now(),
                  locked_until = NULL,
                  lease_token = NULL
              WHERE id = @outboxId
                AND processed_at IS NULL
                AND lease_token = @leaseToken;
              """;

        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        cmd.Parameters.AddWithValue("outboxId", outboxId);
        cmd.Parameters.AddWithValue("leaseToken", leaseToken);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task InsertAuditEventsAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        IReadOnlyList<PolicyAuditEvent> events,
        CancellationToken ct)
    {
        if (events.Count == 0)
        {
            return;
        }

        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO policy_audit_events (
                id,
                policy_id,
                version_id,
                actor,
                actor_role,
                action,
                from_state,
                to_state,
                reason,
                created_at)
            VALUES (
                @id,
                @policyId,
                @versionId,
                @actor,
                @actorRole,
                @action,
                @fromState,
                @toState,
                @reason,
                now());
            """,
            conn,
            tx);

        var pId = cmd.Parameters.Add("id", NpgsqlTypes.NpgsqlDbType.Uuid);
        var pPolicyId = cmd.Parameters.Add("policyId", NpgsqlTypes.NpgsqlDbType.Uuid);
        var pVersionId = cmd.Parameters.Add("versionId", NpgsqlTypes.NpgsqlDbType.Uuid);
        var pActor = cmd.Parameters.Add("actor", NpgsqlTypes.NpgsqlDbType.Varchar, 128);
        var pActorRole = cmd.Parameters.Add("actorRole", NpgsqlTypes.NpgsqlDbType.Varchar, 64);
        var pAction = cmd.Parameters.Add("action", NpgsqlTypes.NpgsqlDbType.Varchar, 64);
        var pFromState = cmd.Parameters.Add("fromState", NpgsqlTypes.NpgsqlDbType.Varchar, 32);
        var pToState = cmd.Parameters.Add("toState", NpgsqlTypes.NpgsqlDbType.Varchar, 32);
        var pReason = cmd.Parameters.Add("reason", NpgsqlTypes.NpgsqlDbType.Text);

        foreach (var audit in events)
        {
            pId.Value = audit.Id == Guid.Empty ? Guid.NewGuid() : audit.Id;
            pPolicyId.Value = (object?)audit.PolicyId ?? DBNull.Value;
            pVersionId.Value = (object?)audit.VersionId ?? DBNull.Value;
            pActor.Value = audit.Actor;
            pActorRole.Value = audit.ActorRole;
            pAction.Value = audit.Action;
            pFromState.Value = (object?)audit.FromState?.ToString() ?? DBNull.Value;
            pToState.Value = (object?)audit.ToState?.ToString() ?? DBNull.Value;
            pReason.Value = (object?)audit.Reason ?? DBNull.Value;
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    private static string NormalizeError(string? error)
    {
        var trimmed = string.IsNullOrWhiteSpace(error) ? "Unknown indexing failure." : error.Trim();
        return trimmed.Length <= MaxStoredErrorLength
            ? trimmed
            : trimmed[..MaxStoredErrorLength];
    }
}
