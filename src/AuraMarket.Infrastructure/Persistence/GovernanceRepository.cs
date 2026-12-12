using System.Text.Json;
using AuraMarket.Contracts;
using AuraMarket.Governance.Abstractions;
using AuraMarket.Governance.Entities;
using AuraMarket.Governance.Exceptions;
using AuraMarket.Governance.Services;
using AuraMarket.Ingestion.Entities;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AuraMarket.Infrastructure.Persistence;

/// <summary>
/// EF Core / PostgreSQL implementation of <see cref="IGovernanceRepository"/> with DB-generated timestamps
/// and translation of Postgres unique-index and xmin concurrency conflicts into <see cref="ConflictException"/>.
/// </summary>
public sealed class GovernanceRepository(AuraMarketDbContext db) : IGovernanceRepository
{
    private readonly AuraMarketDbContext _db = db ?? throw new ArgumentNullException(nameof(db));

    public Task<bool> PolicyExistsAsync(string merchantId, PolicyType policyType, CancellationToken ct = default) =>
        _db.Policies.AnyAsync(p => p.MerchantId == merchantId && p.PolicyType == policyType, ct);

    public Task<Policy?> GetPolicyWithVersionsAsync(Guid policyId, CancellationToken ct = default) =>
        _db.Policies
            .Include(p => p.Versions)
            .FirstOrDefaultAsync(p => p.Id == policyId, ct);

    public Task<PolicyVersion?> GetVersionByIdAsync(Guid versionId, CancellationToken ct = default) =>
        _db.PolicyVersions.FirstOrDefaultAsync(v => v.Id == versionId, ct);

    public async Task AddPolicyAsync(Policy policy, CancellationToken ct = default) =>
        await _db.Policies.AddAsync(policy, ct);

    public async Task AddVersionAsync(PolicyVersion version, CancellationToken ct = default) =>
        await _db.PolicyVersions.AddAsync(version, ct);

    public async Task AddAuditEventAsync(PolicyAuditEvent auditEvent, CancellationToken ct = default) =>
        await _db.PolicyAuditEvents.AddAsync(auditEvent, ct);

    public async Task EnqueueOutboxEventAsync(
        string eventType,
        Guid versionId,
        string payloadJson,
        CancellationToken ct = default)
    {
        var message = new OutboxMessage
        {
            Id = Guid.NewGuid(),
            EventType = eventType,
            VersionId = versionId,
            PayloadJson = payloadJson,
            Attempts = 0,
            LockedUntil = null,
            ProcessedAt = null,
            LastError = null
        };

        await _db.OutboxMessages.AddAsync(message, ct);
    }

    public async Task SaveChangesAsync(CancellationToken ct = default)
    {
        _db.ChangeTracker.DetectChanges();
        if (!_db.ChangeTracker.HasChanges())
        {
            return;
        }

        var ownsTransaction = _db.Database.CurrentTransaction is null;
        await using var transaction = ownsTransaction
            ? await _db.Database.BeginTransactionAsync(ct)
            : null;

        try
        {
            var dbNow = await GetDatabaseNowAsync(ct);
            ApplyDatabaseTimestamps(dbNow);

            await _db.SaveChangesAsync(ct);

            if (transaction is not null)
            {
                await transaction.CommitAsync(ct);
            }
        }
        catch (DbUpdateConcurrencyException ex)
        {
            if (transaction is not null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }

            throw new ConflictException(
                "The policy version was modified concurrently by another request. Reload the latest version and try again.",
                ex);
        }
        catch (DbUpdateException ex) when (TryFindPostgresUniqueViolation(ex, out var pgEx))
        {
            if (transaction is not null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }

            throw TranslateUniqueViolation(pgEx);
        }
        catch
        {
            if (transaction is not null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }

            throw;
        }
    }

    public async Task<IReadOnlyList<PolicyDto>> ListPoliciesAsync(string? merchantId = null, CancellationToken ct = default)
    {
        var query = _db.Policies
            .AsNoTracking()
            .Include(p => p.Versions)
            .AsQueryable();

        if (!string.IsNullOrWhiteSpace(merchantId))
        {
            var normalized = merchantId.Trim();
            query = query.Where(p => p.MerchantId == normalized);
        }

        var policies = await query
            .OrderBy(p => p.MerchantId)
            .ThenBy(p => p.PolicyType)
            .ToListAsync(ct);

        var versionIds = policies
            .SelectMany(p => p.Versions)
            .Select(v => v.Id)
            .Distinct()
            .ToList();

        var outboxStats = await LoadLatestOutboxStatsAsync(versionIds, ct);

        return policies
            .Select(p => MapPolicyDto(p, outboxStats, includeAuditEvents: false))
            .ToList();
    }

    public async Task<PolicyDto?> GetPolicyDetailAsync(Guid policyId, CancellationToken ct = default)
    {
        var policy = await _db.Policies
            .AsNoTracking()
            .AsSplitQuery()
            .Include(p => p.Versions)
            .Include(p => p.AuditEvents)
            .FirstOrDefaultAsync(p => p.Id == policyId, ct);

        if (policy is null)
        {
            return null;
        }

        var versionIds = policy.Versions.Select(v => v.Id).Distinct().ToList();
        var outboxStats = await LoadLatestOutboxStatsAsync(versionIds, ct);

        return MapPolicyDto(policy, outboxStats, includeAuditEvents: true);
    }

    public Task<Policy?> GetPolicyWithVersionsReadOnlyAsync(Guid policyId, CancellationToken ct = default) =>
        _db.Policies
            .AsNoTracking()
            .Include(p => p.Versions)
            .FirstOrDefaultAsync(p => p.Id == policyId, ct);

    public static VersionDto ToVersionDto(
        PolicyVersion version,
        string? lastIndexingError = null,
        int indexingAttempts = 0) =>
        new(
            version.Id,
            version.PolicyId,
            version.VersionNumber,
            version.State,
            version.Content,
            version.Author,
            version.ApprovedBy,
            version.CreatedAt,
            version.ApprovedAt,
            version.ActivatedAt,
            lastIndexingError,
            indexingAttempts);

    private async Task<DateTimeOffset> GetDatabaseNowAsync(CancellationToken ct)
    {
        var dbNow = await _db.Database
            .SqlQueryRaw<DateTimeOffset>("SELECT now() AS \"Value\"")
            .SingleAsync(ct);
        return dbNow.ToUniversalTime();
    }

    private void ApplyDatabaseTimestamps(DateTimeOffset dbNow)
    {
        var approvedVersions = new Dictionary<Guid, PolicyVersion>();

        foreach (var entry in _db.ChangeTracker.Entries())
        {
            if (entry.State == EntityState.Added)
            {
                switch (entry.Entity)
                {
                    case Policy policy:
                        policy.CreatedAt = dbNow;
                        break;
                    case PolicyVersion version:
                        version.CreatedAt = dbNow;
                        break;
                    case PolicyAuditEvent audit:
                        audit.CreatedAt = dbNow;
                        break;
                    case OutboxMessage outbox:
                        outbox.CreatedAt = dbNow;
                        outbox.NextAttemptAt = dbNow;
                        break;
                }
            }
            else if (entry.State == EntityState.Modified && entry.Entity is PolicyVersion modifiedVersion)
            {
                var stateProp = entry.Property(nameof(PolicyVersion.State));
                if (stateProp.IsModified && modifiedVersion.State == PolicyState.ApprovedIndexing)
                {
                    modifiedVersion.ApprovedAt = dbNow;
                    approvedVersions[modifiedVersion.Id] = modifiedVersion;
                }
            }
        }

        if (approvedVersions.Count == 0)
        {
            return;
        }

        foreach (var entry in _db.ChangeTracker.Entries<OutboxMessage>())
        {
            if (entry.State == EntityState.Added &&
                entry.Entity.EventType == PolicyGovernanceService.VersionApprovedEventType &&
                approvedVersions.TryGetValue(entry.Entity.VersionId, out var version))
            {
                entry.Entity.PayloadJson = JsonSerializer.Serialize(new
                {
                    policyId = version.PolicyId,
                    versionId = version.Id,
                    versionNumber = version.VersionNumber,
                    approvedBy = version.ApprovedBy,
                    approvedAt = dbNow
                });
            }
        }
    }

    private async Task<Dictionary<Guid, (string? LastError, int Attempts)>> LoadLatestOutboxStatsAsync(
        IReadOnlyCollection<Guid> versionIds,
        CancellationToken ct)
    {
        var result = new Dictionary<Guid, (string? LastError, int Attempts)>();
        if (versionIds.Count == 0)
        {
            return result;
        }

        var rows = await _db.OutboxMessages
            .AsNoTracking()
            .Where(m => versionIds.Contains(m.VersionId))
            .OrderByDescending(m => m.CreatedAt)
            .ThenByDescending(m => m.Id)
            .Select(m => new { m.VersionId, m.LastError, m.Attempts })
            .ToListAsync(ct);

        foreach (var row in rows)
        {
            result.TryAdd(row.VersionId, (row.LastError, row.Attempts));
        }

        return result;
    }

    private static PolicyDto MapPolicyDto(
        Policy policy,
        IReadOnlyDictionary<Guid, (string? LastError, int Attempts)> outboxStats,
        bool includeAuditEvents)
    {
        var versions = policy.Versions
            .OrderBy(v => v.VersionNumber)
            .Select(v =>
            {
                outboxStats.TryGetValue(v.Id, out var stats);
                return ToVersionDto(v, stats.LastError, stats.Attempts);
            })
            .ToList();

        var audits = includeAuditEvents
            ? policy.AuditEvents
                .OrderBy(a => a.CreatedAt)
                .ThenBy(a => a.Id)
                .Select(a => new AuditEventDto(
                    a.Id,
                    a.PolicyId,
                    a.VersionId,
                    a.Actor,
                    a.ActorRole,
                    a.Action,
                    a.FromState,
                    a.ToState,
                    a.Reason,
                    a.CreatedAt))
                .ToList()
            : [];

        return new PolicyDto(
            policy.Id,
            policy.MerchantId,
            policy.PolicyType,
            policy.CreatedAt,
            versions,
            audits);
    }

    private static bool TryFindPostgresUniqueViolation(Exception ex, out PostgresException postgresException)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is PostgresException pg && pg.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                postgresException = pg;
                return true;
            }
        }

        postgresException = null!;
        return false;
    }

    private static ConflictException TranslateUniqueViolation(PostgresException pgEx)
    {
        var detail = pgEx.ConstraintName switch
        {
            "ux_policies_merchant_type" =>
                "A policy of this type already exists for the specified merchant.",
            "ux_policy_versions_one_in_progress" =>
                "This policy already has an in-progress version (Draft, InReview, or ApprovedIndexing). Withdraw or complete it before creating another version.",
            "ux_policy_versions_one_active" =>
                "This policy already has an Active version.",
            "ux_policy_versions_policy_version_number" =>
                "A competing version number was created concurrently for this policy. Reload and try again.",
            _ =>
                "A database uniqueness conflict occurred while saving the policy change."
        };

        return new ConflictException(detail, pgEx);
    }
}
