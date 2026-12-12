using AuraMarket.Contracts;

namespace AuraMarket.Governance.Entities;

/// <summary>
/// Append-only governance and security audit event record.
/// </summary>
public sealed class PolicyAuditEvent
{
    public Guid Id { get; set; }
    public Guid? PolicyId { get; set; }
    public Policy? Policy { get; set; }
    public Guid? VersionId { get; set; }
    public string Actor { get; set; } = string.Empty;
    public string ActorRole { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public PolicyState? FromState { get; set; }
    public PolicyState? ToState { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
