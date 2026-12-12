using Pgvector;

namespace AuraMarket.Ingestion.Entities;

/// <summary>
/// Indexed chunk belonging to an approved/active policy version with its 384-dim pgvector embedding.
/// </summary>
public sealed class PolicyChunk
{
    public Guid Id { get; set; }
    public Guid VersionId { get; set; }
    public int ChunkNo { get; set; }
    public string Content { get; set; } = string.Empty;
    public Vector Embedding { get; set; } = new(new float[384]);
    public DateTimeOffset CreatedAt { get; set; }
}
