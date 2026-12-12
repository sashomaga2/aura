namespace AuraMarket.Contracts;

public sealed record PolicyQueryRequest(
    string Question,
    string? MerchantId = null);

public sealed record CitationDto(
    int Ref,
    Guid DocumentId,
    string MerchantId,
    PolicyType PolicyType,
    Guid VersionId,
    int VersionNumber,
    DateTimeOffset ApprovedAt,
    string ApprovedBy,
    string Excerpt);

public sealed record PolicyQueryResponse(
    string Answer,
    IReadOnlyList<CitationDto> Citations,
    DateTimeOffset RetrievalSnapshotAt);
