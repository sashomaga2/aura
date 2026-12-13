using AuraMarket.Contracts;
using AuraMarket.Ingestion.Entities;

namespace AuraMarket.Ingestion.Abstractions;

/// <summary>
/// Outbox row leased by IndexingWorker for out-of-transaction scanning and embedding.
/// </summary>
public sealed record ClaimedOutboxItem(
    Guid OutboxId,
    string EventType,
    Guid VersionId,
    string PayloadJson,
    int Attempts,
    DateTimeOffset CreatedAt,
    Guid LeaseToken);

/// <summary>
/// Minimal version projection read before generating embeddings.
/// </summary>
public sealed record VersionIndexingSnapshot(
    Guid VersionId,
    Guid PolicyId,
    PolicyState State,
    string Content,
    DateTimeOffset? ApprovedAt);

/// <summary>
/// Outcome of the atomic chunk-write and activation transaction.
/// </summary>
public enum ActivationOutcome
{
    Activated,
    AlreadyActive,
    SkippedNonApproved,
    AlreadyProcessed,
    LeaseLost
}

/// <summary>
/// Transactional persistence contract for outbox leasing, atomic chunk/activation writes, and dead-lettering.
/// </summary>
public interface IIngestionRepository
{
    Task<ClaimedOutboxItem?> ClaimNextOutboxItemAsync(
        TimeSpan lease,
        CancellationToken ct = default);

    Task<VersionIndexingSnapshot?> GetVersionForIndexingAsync(
        Guid versionId,
        CancellationToken ct = default);

    Task<ActivationOutcome> ReplaceChunksAndActivateTransactionAsync(
        Guid versionId,
        Guid outboxId,
        Guid leaseToken,
        IReadOnlyList<PolicyChunk> chunks,
        CancellationToken ct = default);

    Task MarkOutboxProcessedAsync(
        Guid outboxId,
        Guid leaseToken,
        CancellationToken ct = default);

    Task MarkOutboxFailedOrDeadLetterAsync(
        Guid outboxId,
        Guid versionId,
        Guid leaseToken,
        string error,
        TimeSpan backoff,
        int maxAttempts,
        bool forceDeadLetter,
        CancellationToken ct = default);
}
