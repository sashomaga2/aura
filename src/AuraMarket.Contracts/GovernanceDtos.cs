namespace AuraMarket.Contracts;

public sealed record CreatePolicyRequest(
    string MerchantId,
    PolicyType PolicyType,
    string Content);

public sealed record CreateDraftVersionRequest(string Content);

public sealed record UpdateDraftRequest(string Content);

public sealed record DecisionRequest(string? Reason = null);

public sealed record VersionDto(
    Guid Id,
    Guid PolicyId,
    int VersionNumber,
    PolicyState State,
    string Content,
    string Author,
    string? ApprovedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ApprovedAt,
    DateTimeOffset? ActivatedAt,
    string? LastIndexingError,
    int IndexingAttempts);

public sealed record AuditEventDto(
    Guid Id,
    Guid? PolicyId,
    Guid? VersionId,
    string Actor,
    string ActorRole,
    string Action,
    PolicyState? FromState,
    PolicyState? ToState,
    string? Reason,
    DateTimeOffset CreatedAt);

public sealed record PolicyDto(
    Guid Id,
    string MerchantId,
    PolicyType PolicyType,
    DateTimeOffset CreatedAt,
    IReadOnlyList<VersionDto> Versions,
    IReadOnlyList<AuditEventDto> AuditEvents);

public enum DiffLineKind
{
    Unchanged,
    Added,
    Removed
}

public sealed record DiffLineDto(
    DiffLineKind Kind,
    string Text,
    int? OldLineNumber,
    int? NewLineNumber);

public sealed record DiffDto(
    Guid PolicyId,
    Guid CandidateVersionId,
    int CandidateVersionNumber,
    Guid? ActiveVersionId,
    int? ActiveVersionNumber,
    IReadOnlyList<DiffLineDto> Lines);
