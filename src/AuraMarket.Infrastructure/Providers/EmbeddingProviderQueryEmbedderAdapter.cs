using AuraMarket.Ingestion.Abstractions;
using AuraMarket.Retrieval.Abstractions;

namespace AuraMarket.Infrastructure.Providers;

/// <summary>
/// Bridges Ingestion's <see cref="IEmbeddingProvider"/> to Retrieval's <see cref="IQueryEmbedder"/>
/// so Retrieval stays decoupled from Ingestion.
/// </summary>
internal sealed class EmbeddingProviderQueryEmbedderAdapter(IEmbeddingProvider embeddingProvider) : IQueryEmbedder
{
    private readonly IEmbeddingProvider _embeddingProvider =
        embeddingProvider ?? throw new ArgumentNullException(nameof(embeddingProvider));

    public Task<float[]> EmbedQueryAsync(string question, CancellationToken ct = default) =>
        _embeddingProvider.EmbedAsync(question, ct);
}
