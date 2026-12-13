namespace AuraMarket.Retrieval.Abstractions;

/// <summary>
/// Produces fixed-dimension dense query embeddings without coupling Retrieval to Ingestion.
/// </summary>
public interface IQueryEmbedder
{
    Task<float[]> EmbedQueryAsync(string question, CancellationToken ct = default);
}
