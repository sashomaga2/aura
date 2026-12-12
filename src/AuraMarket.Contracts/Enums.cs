namespace AuraMarket.Contracts;

/// <summary>
/// Supported policy categories per merchant.
/// </summary>
public enum PolicyType
{
    Return,
    Warranty,
    Fulfillment
}

/// <summary>
/// Unified lifecycle state of a policy version stored in PostgreSQL as exact enum names.
/// </summary>
public enum PolicyState
{
    Draft,
    InReview,
    ApprovedIndexing,
    Active,
    Rejected,
    Superseded,
    Revoked,
    Withdrawn,
    IndexingFailed
}

/// <summary>
/// Simulated caller role supplied via the X-Aura-Role request header.
/// </summary>
public enum ActorRole
{
    Merchant,
    ComplianceOfficer,
    SupportAgent
}
