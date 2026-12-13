namespace AuraMarket.Retrieval.Models;

/// <summary>
/// Configuration options controlling vector similarity floor, candidate limit, and embedding dimensionality.
/// </summary>
public sealed class RetrievalOptions
{
    public double MinCosineSimilarity { get; init; } = 0.2;
    public int TopK { get; init; } = 5;
    public int ExpectedDimensions { get; init; } = 384;
}
