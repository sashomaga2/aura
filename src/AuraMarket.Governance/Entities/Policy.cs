using AuraMarket.Contracts;

namespace AuraMarket.Governance.Entities;

/// <summary>
/// Aggregate root representing a merchant policy uniquely identified by (MerchantId, PolicyType).
/// </summary>
public sealed class Policy
{
    public Guid Id { get; set; }
    public string MerchantId { get; set; } = string.Empty;
    public PolicyType PolicyType { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public ICollection<PolicyVersion> Versions { get; set; } = new List<PolicyVersion>();
    public ICollection<PolicyAuditEvent> AuditEvents { get; set; } = new List<PolicyAuditEvent>();
}
