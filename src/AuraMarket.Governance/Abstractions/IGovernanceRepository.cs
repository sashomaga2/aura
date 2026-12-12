using AuraMarket.Contracts;
using AuraMarket.Governance.Entities;

namespace AuraMarket.Governance.Abstractions;

/// <summary>
/// Persistence boundary for policy governance state, audit log rows, and transactional outbox events.
/// </summary>
public interface IGovernanceRepository
{
    Task<bool> PolicyExistsAsync(string merchantId, PolicyType policyType, CancellationToken ct = default);

    Task<Policy?> GetPolicyWithVersionsAsync(Guid policyId, CancellationToken ct = default);

    Task<PolicyVersion?> GetVersionByIdAsync(Guid versionId, CancellationToken ct = default);

    Task AddPolicyAsync(Policy policy, CancellationToken ct = default);

    Task AddVersionAsync(PolicyVersion version, CancellationToken ct = default);

    Task AddAuditEventAsync(PolicyAuditEvent auditEvent, CancellationToken ct = default);

    Task EnqueueOutboxEventAsync(string eventType, Guid versionId, string payloadJson, CancellationToken ct = default);

    Task SaveChangesAsync(CancellationToken ct = default);
}
