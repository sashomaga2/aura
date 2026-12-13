using AuraMarket.Governance.Abstractions;
using AuraMarket.Governance.Entities;
using AuraMarket.Retrieval.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace AuraMarket.Infrastructure.Persistence;

/// <summary>
/// Persists Layer 0 prompt-injection block events into policy_audit_events without requiring a policy row.
/// </summary>
public sealed class SecurityAuditLogger(AuraMarketDbContext db, IClock? clock = null) : ISecurityAuditLogger
{
    public const string BlockedQueryAction = "QueryBlockedInputGuard";
    private const int MaxActorLength = 128;
    private const int MaxRoleLength = 64;
    private const int MaxReasonLength = 4000;

    private readonly AuraMarketDbContext _db = db ?? throw new ArgumentNullException(nameof(db));
    private readonly IClock? _clock = clock;

    public async Task LogBlockedQueryAsync(
        string actor,
        string role,
        string reason,
        CancellationToken ct = default)
    {
        var createdAt = await ResolveTimestampAsync(ct);

        var audit = new PolicyAuditEvent
        {
            Id = Guid.NewGuid(),
            PolicyId = null,
            VersionId = null,
            Actor = NormalizeBounded(actor, "anonymous", MaxActorLength),
            ActorRole = NormalizeBounded(role, "Unknown", MaxRoleLength),
            Action = BlockedQueryAction,
            FromState = null,
            ToState = null,
            Reason = NormalizeBounded(reason, "Blocked by input guard.", MaxReasonLength),
            CreatedAt = createdAt
        };

        await _db.PolicyAuditEvents.AddAsync(audit, ct);
        await _db.SaveChangesAsync(ct);
    }

    private async Task<DateTimeOffset> ResolveTimestampAsync(CancellationToken ct)
    {
        var isPostgres = _db.Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true;
        if (!isPostgres)
        {
            return _clock?.UtcNow ?? DateTimeOffset.UtcNow;
        }

        var dbNow = await _db.Database
            .SqlQueryRaw<DateTimeOffset>("SELECT now() AS \"Value\"")
            .SingleAsync(ct);
        return dbNow.ToUniversalTime();
    }

    private static string NormalizeBounded(string? value, string fallback, int maxLength)
    {
        var normalized = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        return normalized.Length <= maxLength
            ? normalized
            : normalized[..maxLength];
    }
}
