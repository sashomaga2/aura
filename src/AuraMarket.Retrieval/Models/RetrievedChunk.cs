using AuraMarket.Contracts;

namespace AuraMarket.Retrieval.Models;

/// <summary>
/// Active policy chunk candidate returned by retrieval storage along with its active version metadata.
/// </summary>
public sealed record RetrievedChunk(
    Guid ChunkId,
    Guid DocumentId,
    string MerchantId,
    PolicyType PolicyType,
    Guid VersionId,
    int VersionNumber,
    DateTimeOffset ApprovedAt,
    string ApprovedBy,
    int ChunkNo,
    string Content,
    double Score = 0.0);
