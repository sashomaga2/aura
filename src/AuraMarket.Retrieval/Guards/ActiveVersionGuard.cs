using AuraMarket.Retrieval.Abstractions;
using AuraMarket.Retrieval.Models;

namespace AuraMarket.Retrieval.Guards;

/// <summary>
/// Re-validates candidate chunks against the active_policy_versions view before LLM generation.
/// </summary>
public sealed class ActiveVersionGuard(IRetrievalRepository repository)
{
    private readonly IRetrievalRepository _repository = repository ?? throw new ArgumentNullException(nameof(repository));

    public async Task<IReadOnlyList<RetrievedChunk>> FilterActiveAsync(
        IReadOnlyList<RetrievedChunk> candidates,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        if (candidates.Count == 0)
        {
            return [];
        }

        var distinctVersionIds = candidates
            .Select(c => c.VersionId)
            .Distinct()
            .ToArray();

        var activeIds = await _repository.GetActiveVersionIdsAsync(distinctVersionIds, ct);
        if (activeIds is null || activeIds.Count == 0)
        {
            return [];
        }

        return candidates
            .Where(c => activeIds.Contains(c.VersionId))
            .ToList();
    }
}
