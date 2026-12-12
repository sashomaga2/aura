namespace AuraMarket.Ingestion.Abstractions;

/// <summary>
/// A deterministic slice of policy Markdown content ready for scanning and embedding.
/// </summary>
public sealed record ChunkSlice(int ChunkNo, string Content);

/// <summary>
/// Splits policy Markdown into bounded, deterministic slices for vector indexing.
/// </summary>
public interface IPolicyChunker
{
    IReadOnlyList<ChunkSlice> Chunk(string markdownContent);
}
