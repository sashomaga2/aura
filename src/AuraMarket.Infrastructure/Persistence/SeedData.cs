using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AuraMarket.Contracts;
using AuraMarket.Governance.Entities;
using AuraMarket.Ingestion.Entities;
using Microsoft.EntityFrameworkCore;
using Pgvector;

namespace AuraMarket.Infrastructure.Persistence;

public static partial class SeedData
{
    public static readonly string[] SeededMerchants = ["m_techzone", "m_homestyle", "m_urbanwear"];

    private sealed record SeedSpec(
        string MerchantId,
        PolicyType PolicyType,
        string ActiveContent,
        string? SupersededContent = null,
        string? DraftContent = null);

    private static readonly SeedSpec[] Specs =
    [
        new(
            "m_techzone",
            PolicyType.Return,
            ActiveContent:
                "# TechZone Standard Return Policy\n\nUnopened electronics may be returned within 30 days of delivery with original packaging and receipt.\n\nOpened electronics returned within 14 days incur a 15% restocking fee unless defective. Use code RMA-402 on standard warehouse return labels.",
            SupersededContent:
                "# TechZone Legacy Return Policy (v1)\n\nUnopened electronics may be returned within 15 days of delivery with original receipt. Warehouse code RMA-101.",
            DraftContent:
                "# TechZone VIP Promotional Return Draft\n\nGold-tier members qualify for a 60-day VIP promotional return window on laptops and tablets with zero restocking fee. Special promo code PROMO-60VIP applies."),
        new(
            "m_techzone",
            PolicyType.Warranty,
            ActiveContent:
                "# TechZone Hardware Warranty\n\nAll TechZone branded electronics include a 1-year limited manufacturer warranty covering hardware defects and battery failure under normal use."),
        new(
            "m_techzone",
            PolicyType.Fulfillment,
            ActiveContent:
                "# TechZone Fulfillment Guidelines\n\nIn-stock orders ship within 2 business days from regional hubs. Orders above $75 qualify for free express shipping."),
        new(
            "m_homestyle",
            PolicyType.Return,
            ActiveContent:
                "# HomeStyle Standard Return Policy\n\nUnused furniture and decor in original packaging may be returned within 45 days of delivery. Custom-built upholstery is final sale.",
            SupersededContent:
                "# HomeStyle Legacy Return Policy (v1)\n\nUnused home goods may be returned within 30 days with a $25 pickup fee.",
            DraftContent:
                "# HomeStyle Seasonal Trial Return Draft\n\nCustomers may return oversized mattresses and woven area rugs under our 90-day seasonal trial return program with free courier pickup."),
        new(
            "m_homestyle",
            PolicyType.Warranty,
            ActiveContent:
                "# HomeStyle Furniture Warranty\n\nSolid wood frames and dining tables carry a 2-year structural warranty against joinery defects and warping."),
        new(
            "m_homestyle",
            PolicyType.Fulfillment,
            ActiveContent:
                "# HomeStyle Freight Fulfillment\n\nOversized freight items deliver within 5 to 7 business days with scheduled curbside drop-off."),
        new(
            "m_urbanwear",
            PolicyType.Return,
            ActiveContent:
                "# UrbanWear Standard Return Policy\n\nUnworn apparel with original tags attached may be returned within 30 days for a full refund. Final-sale clearance items are non-returnable.",
            SupersededContent:
                "# UrbanWear Legacy Return Policy (v1)\n\nUnworn apparel may be exchanged for store credit within 21 days.",
            DraftContent:
                "# UrbanWear Loyalty Exchange Draft\n\nLoyalty members receive a 45-day loyalty member exchange and instant store credit on seasonal footwear."),
        new(
            "m_urbanwear",
            PolicyType.Warranty,
            ActiveContent:
                "# UrbanWear Craftsmanship Guarantee\n\nOuterwear seams and zippers are covered by a 6-month craftsmanship replacement guarantee."),
        new(
            "m_urbanwear",
            PolicyType.Fulfillment,
            ActiveContent:
                "# UrbanWear Dispatch Guidelines\n\nOrders placed before 2 PM local warehouse time ship the same business day with tracked ground delivery.")
    ];

    public static async Task SeedAsync(AuraMarketDbContext db, CancellationToken ct = default)
    {
        var isPostgres = db.Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true;
        await using var tx = isPostgres ? await db.Database.BeginTransactionAsync(ct) : null;

        if (isPostgres)
        {
            await db.Database.ExecuteSqlRawAsync("DO $$ BEGIN PERFORM pg_advisory_xact_lock(7391042); END $$;", ct);
        }

        var existingCount = await db.Policies
            .CountAsync(p => SeededMerchants.Contains(p.MerchantId), ct);
        if (existingCount >= Specs.Length)
        {
            if (tx is not null)
            {
                await tx.CommitAsync(ct);
            }
            return;
        }

        var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

        foreach (var spec in Specs)
        {
            var policyExists = await db.Policies
                .AnyAsync(p => p.MerchantId == spec.MerchantId && p.PolicyType == spec.PolicyType, ct);
            if (policyExists)
            {
                continue;
            }

            var policyId = DeterministicGuid($"policy:{spec.MerchantId}:{spec.PolicyType}");
            var policy = new Policy
            {
                Id = policyId,
                MerchantId = spec.MerchantId,
                PolicyType = spec.PolicyType,
                CreatedAt = now.AddDays(-35)
            };
            db.Policies.Add(policy);

            var versionNo = 1;
            var author = $"merchant.{spec.MerchantId.Replace("m_", string.Empty)}";
            const string approver = "officer.ivanova";

            if (spec.SupersededContent is not null)
            {
                var v1Id = DeterministicGuid($"version:{spec.MerchantId}:{spec.PolicyType}:v{versionNo}");
                var v1ApprovedAt = now.AddDays(-30);
                var v1ActivatedAt = v1ApprovedAt.AddMinutes(2);

                db.PolicyVersions.Add(new PolicyVersion
                {
                    Id = v1Id,
                    PolicyId = policyId,
                    VersionNumber = versionNo,
                    State = PolicyState.Superseded,
                    Content = spec.SupersededContent,
                    Author = author,
                    ApprovedBy = approver,
                    CreatedAt = now.AddDays(-32),
                    ApprovedAt = v1ApprovedAt,
                    ActivatedAt = v1ActivatedAt
                });

                AddAudit(db, policyId, v1Id, author, "Merchant", "Created", null, PolicyState.Draft, null, now.AddDays(-32));
                AddAudit(db, policyId, v1Id, author, "Merchant", "Submitted", PolicyState.Draft, PolicyState.InReview, null, now.AddDays(-31));
                AddAudit(db, policyId, v1Id, approver, "ComplianceOfficer", "Approved", PolicyState.InReview, PolicyState.ApprovedIndexing, "Initial baseline policy", v1ApprovedAt);
                AddAudit(db, policyId, v1Id, "system.worker", "System", "Activated", PolicyState.ApprovedIndexing, PolicyState.Active, null, v1ActivatedAt);
                AddAudit(db, policyId, v1Id, "system.worker", "System", "Superseded", PolicyState.Active, PolicyState.Superseded, "Superseded by newer version", now.AddHours(-1));

                versionNo++;
            }

            var activeVersionId = DeterministicGuid($"version:{spec.MerchantId}:{spec.PolicyType}:v{versionNo}");
            var activeApprovedAt = now.AddHours(-2);
            var activeActivatedAt = now.AddHours(-1);

            db.PolicyVersions.Add(new PolicyVersion
            {
                Id = activeVersionId,
                PolicyId = policyId,
                VersionNumber = versionNo,
                State = PolicyState.Active,
                Content = spec.ActiveContent,
                Author = author,
                ApprovedBy = approver,
                CreatedAt = now.AddHours(-4),
                ApprovedAt = activeApprovedAt,
                ActivatedAt = activeActivatedAt
            });

            AddAudit(db, policyId, activeVersionId, author, "Merchant", "Created", null, PolicyState.Draft, null, now.AddHours(-4));
            AddAudit(db, policyId, activeVersionId, author, "Merchant", "Submitted", PolicyState.Draft, PolicyState.InReview, null, now.AddHours(-3));
            AddAudit(db, policyId, activeVersionId, approver, "ComplianceOfficer", "Approved", PolicyState.InReview, PolicyState.ApprovedIndexing, "Verified compliance terms", activeApprovedAt);
            AddAudit(db, policyId, activeVersionId, "system.worker", "System", "Activated", PolicyState.ApprovedIndexing, PolicyState.Active, null, activeActivatedAt);

            var paragraphs = SplitChunks(spec.ActiveContent);
            for (var i = 0; i < paragraphs.Count; i++)
            {
                var chunkText = paragraphs[i];
                db.PolicyChunks.Add(new PolicyChunk
                {
                    Id = DeterministicGuid($"chunk:{activeVersionId}:{i + 1}"),
                    VersionId = activeVersionId,
                    ChunkNo = i + 1,
                    Content = chunkText,
                    Embedding = ComputeDeterministicEmbedding(chunkText),
                    CreatedAt = activeActivatedAt
                });
            }

            versionNo++;

            if (spec.DraftContent is not null)
            {
                var draftId = DeterministicGuid($"version:{spec.MerchantId}:{spec.PolicyType}:v{versionNo}");
                db.PolicyVersions.Add(new PolicyVersion
                {
                    Id = draftId,
                    PolicyId = policyId,
                    VersionNumber = versionNo,
                    State = PolicyState.Draft,
                    Content = spec.DraftContent,
                    Author = author,
                    ApprovedBy = null,
                    CreatedAt = now.AddMinutes(-15),
                    ApprovedAt = null,
                    ActivatedAt = null
                });

                AddAudit(db, policyId, draftId, author, "Merchant", "Created", null, PolicyState.Draft, "Draft revision prepared", now.AddMinutes(-15));
            }
        }

        await db.SaveChangesAsync(ct);

        if (tx is not null)
        {
            await tx.CommitAsync(ct);
        }
    }

    private static void AddAudit(
        AuraMarketDbContext db,
        Guid policyId,
        Guid versionId,
        string actor,
        string actorRole,
        string action,
        PolicyState? fromState,
        PolicyState? toState,
        string? reason,
        DateTimeOffset createdAt)
    {
        db.PolicyAuditEvents.Add(new PolicyAuditEvent
        {
            Id = DeterministicGuid($"audit:{policyId}:{versionId}:{action}:{createdAt.UtcTicks}"),
            PolicyId = policyId,
            VersionId = versionId,
            Actor = actor,
            ActorRole = actorRole,
            Action = action,
            FromState = fromState,
            ToState = toState,
            Reason = reason,
            CreatedAt = createdAt
        });
    }

    private static List<string> SplitChunks(string markdown)
    {
        var blocks = markdown
            .Split(["\r\n\r\n", "\n\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var result = new List<string>();
        foreach (var block in blocks)
        {
            if (!string.IsNullOrWhiteSpace(block))
            {
                result.Add(block);
            }
        }
        return result.Count > 0 ? result : [markdown.Trim()];
    }

    public static Vector ComputeDeterministicEmbedding(string text, int dimensions = 384)
    {
        var values = new float[dimensions];
        foreach (Match match in TokenRegex().Matches(text.ToLowerInvariant()))
        {
            var token = match.Value;
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
            var index = (int)(BitConverter.ToUInt32(hash, 0) % (uint)dimensions);
            var sign = (hash[4] & 1) == 0 ? 1f : -1f;
            values[index] += sign;
        }

        double normSq = 0;
        for (var i = 0; i < dimensions; i++)
        {
            normSq += values[i] * values[i];
        }

        if (normSq == 0)
        {
            values[0] = 1f;
            return new Vector(values);
        }

        var norm = (float)Math.Sqrt(normSq);
        for (var i = 0; i < dimensions; i++)
        {
            values[i] /= norm;
        }

        return new Vector(values);
    }

    private static Guid DeterministicGuid(string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        Span<byte> bytes = stackalloc byte[16];
        hash.AsSpan(0, 16).CopyTo(bytes);
        return new Guid(bytes);
    }

    [GeneratedRegex(@"[a-z0-9\-]+")]
    private static partial Regex TokenRegex();
}
