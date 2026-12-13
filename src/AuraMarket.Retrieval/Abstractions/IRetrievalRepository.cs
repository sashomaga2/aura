using AuraMarket.Retrieval.Models;

namespace AuraMarket.Retrieval.Abstractions;

/// <summary>
/// Read-only retrieval store backed strictly by policy_chunks joined to active_policy_versions.
/// </summary>
public interface IRetrievalRepository
{
    Task<IReadOnlySet<Guid>> GetActiveVersionIdsAsync(
        IEnumerable<Guid> versionIds,
        CancellationToken ct = default);

    Task<IReadOnlyList<RetrievedChunk>> SearchActiveChunksAsync(
        float[] queryVector,
        string? rawQuery,
        string? merchantId,
        int topK,
        CancellationToken ct = default);

    Task<IReadOnlyList<string>> GetActiveMerchantsAsync(CancellationToken ct = default);
}
