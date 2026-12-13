namespace AuraMarket.Retrieval.Abstractions;

/// <summary>
/// Persists security audit events when Layer 0 blocks a suspicious query.
/// </summary>
public interface ISecurityAuditLogger
{
    Task LogBlockedQueryAsync(string actor, string role, string reason, CancellationToken ct = default);
}
