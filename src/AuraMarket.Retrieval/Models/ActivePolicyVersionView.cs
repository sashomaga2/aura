using AuraMarket.Contracts;

namespace AuraMarket.Retrieval.Models;

/// <summary>
/// Read-only projection mapped to the SQL view active_policy_versions.
/// Retrieval joins chunks strictly to this view rather than policy_versions.
/// </summary>
public sealed class ActivePolicyVersionView
{
    public Guid PolicyId { get; set; }
    public string MerchantId { get; set; } = string.Empty;
    public PolicyType PolicyType { get; set; }
    public Guid VersionId { get; set; }
    public int VersionNumber { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public string? ApprovedBy { get; set; }
}
