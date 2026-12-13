namespace AuraMarket.Contracts;

/// <summary>
/// Shared transactional outbox event type identifiers produced by Governance and consumed by Ingestion.
/// </summary>
public static class OutboxEventTypes
{
    public const string VersionApproved = "VersionApproved";
}
