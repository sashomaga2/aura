using AuraMarket.Retrieval.Models;

namespace AuraMarket.Retrieval.Abstractions;

/// <summary>
/// Generates a cited draft answer strictly from guarded active policy chunks.
/// </summary>
public interface IChatProvider
{
    Task<ChatDraft> GenerateDraftAsync(
        string question,
        IReadOnlyList<RetrievedChunk> guardedChunks,
        CancellationToken ct = default);
}
