namespace AuraMarket.Ingestion.Abstractions;

/// <summary>
/// Produces fixed-dimension L2-normalized dense embeddings for policy chunks and queries.
/// </summary>
public interface IEmbeddingProvider
{
    Task<float[]> EmbedAsync(string text, CancellationToken ct = default);
}
