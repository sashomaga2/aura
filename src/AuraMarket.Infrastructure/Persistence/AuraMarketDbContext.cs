using AuraMarket.Governance.Entities;
using AuraMarket.Ingestion.Entities;
using AuraMarket.Retrieval.Models;
using Microsoft.EntityFrameworkCore;
using NpgsqlTypes;

namespace AuraMarket.Infrastructure.Persistence;

public sealed class AuraMarketDbContext : DbContext
{
    public AuraMarketDbContext(DbContextOptions<AuraMarketDbContext> options)
        : base(options)
    {
    }

    public DbSet<Policy> Policies => Set<Policy>();
    public DbSet<PolicyVersion> PolicyVersions => Set<PolicyVersion>();
    public DbSet<PolicyAuditEvent> PolicyAuditEvents => Set<PolicyAuditEvent>();
    public DbSet<PolicyChunk> PolicyChunks => Set<PolicyChunk>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
    public DbSet<ActivePolicyVersionView> ActivePolicyVersions => Set<ActivePolicyVersionView>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.HasPostgresExtension("vector");

        modelBuilder.Entity<Policy>(entity =>
        {
            entity.ToTable("policies", table =>
            {
                table.HasCheckConstraint(
                    "ck_policies_policy_type",
                    "policy_type IN ('Return', 'Warranty', 'Fulfillment')");
            });

            entity.HasKey(p => p.Id);
            entity.Property(p => p.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(p => p.MerchantId).HasColumnName("merchant_id").HasMaxLength(128).IsRequired();
            entity.Property(p => p.PolicyType)
                .HasColumnName("policy_type")
                .HasConversion<string>()
                .HasMaxLength(32)
                .IsRequired();
            entity.Property(p => p.CreatedAt)
                .HasColumnName("created_at")
                .HasDefaultValueSql("now()")
                .IsRequired();

            entity.HasIndex(p => new { p.MerchantId, p.PolicyType })
                .IsUnique()
                .HasDatabaseName("ux_policies_merchant_type");
        });

        modelBuilder.Entity<PolicyVersion>(entity =>
        {
            entity.ToTable("policy_versions", table =>
            {
                table.HasCheckConstraint(
                    "ck_policy_versions_state",
                    "state IN ('Draft', 'InReview', 'ApprovedIndexing', 'Active', 'Rejected', 'Superseded', 'Revoked', 'Withdrawn', 'IndexingFailed')");
            });

            entity.HasKey(v => v.Id);
            entity.Property(v => v.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(v => v.PolicyId).HasColumnName("policy_id").IsRequired();
            entity.Property(v => v.VersionNumber).HasColumnName("version_number").IsRequired();
            entity.Property(v => v.State)
                .HasColumnName("state")
                .HasConversion<string>()
                .HasMaxLength(32)
                .IsRequired();
            entity.Property(v => v.Content).HasColumnName("content").IsRequired();
            entity.Property(v => v.Author).HasColumnName("author").HasMaxLength(128).IsRequired();
            entity.Property(v => v.LastEditedBy).HasColumnName("last_edited_by").HasMaxLength(128);
            entity.Property(v => v.SubmittedBy).HasColumnName("submitted_by").HasMaxLength(128);
            entity.Property(v => v.ApprovedBy).HasColumnName("approved_by").HasMaxLength(128);
            entity.Property(v => v.CreatedAt)
                .HasColumnName("created_at")
                .HasDefaultValueSql("now()")
                .IsRequired();
            entity.Property(v => v.ApprovedAt).HasColumnName("approved_at");
            entity.Property(v => v.ActivatedAt).HasColumnName("activated_at");
            entity.Property(v => v.RowVersion).IsRowVersion();

            entity.HasOne(v => v.Policy)
                .WithMany(p => p.Versions)
                .HasForeignKey(v => v.PolicyId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(v => new { v.PolicyId, v.VersionNumber })
                .IsUnique()
                .HasDatabaseName("ux_policy_versions_policy_version_number");

            entity.HasIndex(v => v.PolicyId, "ux_policy_versions_one_active")
                .IsUnique()
                .HasFilter("state = 'Active'");

            entity.HasIndex(v => v.PolicyId, "ux_policy_versions_one_in_progress")
                .IsUnique()
                .HasFilter("state IN ('Draft', 'InReview', 'ApprovedIndexing')");
        });

        modelBuilder.Entity<PolicyAuditEvent>(entity =>
        {
            entity.ToTable("policy_audit_events");

            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(e => e.PolicyId).HasColumnName("policy_id");
            entity.Property(e => e.VersionId).HasColumnName("version_id");
            entity.Property(e => e.Actor).HasColumnName("actor").HasMaxLength(128).IsRequired();
            entity.Property(e => e.ActorRole).HasColumnName("actor_role").HasMaxLength(64).IsRequired();
            entity.Property(e => e.Action).HasColumnName("action").HasMaxLength(64).IsRequired();
            entity.Property(e => e.FromState)
                .HasColumnName("from_state")
                .HasConversion<string>()
                .HasMaxLength(32);
            entity.Property(e => e.ToState)
                .HasColumnName("to_state")
                .HasConversion<string>()
                .HasMaxLength(32);
            entity.Property(e => e.Reason).HasColumnName("reason");
            entity.Property(e => e.CreatedAt)
                .HasColumnName("created_at")
                .HasDefaultValueSql("now()")
                .IsRequired();

            entity.HasOne(e => e.Policy)
                .WithMany(p => p.AuditEvents)
                .HasForeignKey(e => e.PolicyId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(e => new { e.PolicyId, e.CreatedAt })
                .HasDatabaseName("ix_policy_audit_events_policy_created");
        });

        modelBuilder.Entity<PolicyChunk>(entity =>
        {
            entity.ToTable("policy_chunks");

            entity.HasKey(c => c.Id);
            entity.Property(c => c.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(c => c.VersionId).HasColumnName("version_id").IsRequired();
            entity.Property(c => c.ChunkNo).HasColumnName("chunk_no").IsRequired();
            entity.Property(c => c.Content).HasColumnName("content").IsRequired();
            entity.Property(c => c.Embedding)
                .HasColumnName("embedding")
                .HasColumnType("vector(384)")
                .IsRequired();
            entity.Property(c => c.CreatedAt)
                .HasColumnName("created_at")
                .HasDefaultValueSql("now()")
                .IsRequired();
            entity.Property<NpgsqlTsVector>("SearchVector")
                .HasColumnName("search_vector")
                .HasColumnType("tsvector")
                .HasComputedColumnSql("to_tsvector('english', content)", stored: true);

            entity.HasOne<PolicyVersion>()
                .WithMany()
                .HasForeignKey(c => c.VersionId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(c => new { c.VersionId, c.ChunkNo })
                .IsUnique()
                .HasDatabaseName("ux_policy_chunks_version_chunk_no");

            entity.HasIndex("SearchVector")
                .HasDatabaseName("ix_policy_chunks_search_vector")
                .HasMethod("GIN");
        });

        modelBuilder.Entity<OutboxMessage>(entity =>
        {
            entity.ToTable("outbox_messages");

            entity.HasKey(m => m.Id);
            entity.Property(m => m.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(m => m.EventType).HasColumnName("event_type").HasMaxLength(64).IsRequired();
            entity.Property(m => m.PayloadJson).HasColumnName("payload_json").IsRequired();
            entity.Property(m => m.VersionId).HasColumnName("version_id").IsRequired();
            entity.Property(m => m.Attempts).HasColumnName("attempts").HasDefaultValue(0).IsRequired();
            entity.Property(m => m.LockedUntil).HasColumnName("locked_until");
            entity.Property(m => m.LeaseToken).HasColumnName("lease_token");
            entity.Property(m => m.NextAttemptAt)
                .HasColumnName("next_attempt_at")
                .HasDefaultValueSql("now()")
                .IsRequired();
            entity.Property(m => m.ProcessedAt).HasColumnName("processed_at");
            entity.Property(m => m.LastError).HasColumnName("last_error");
            entity.Property(m => m.CreatedAt)
                .HasColumnName("created_at")
                .HasDefaultValueSql("now()")
                .IsRequired();

            entity.HasOne<PolicyVersion>()
                .WithMany()
                .HasForeignKey(m => m.VersionId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(m => new { m.NextAttemptAt, m.LockedUntil })
                .HasDatabaseName("ix_outbox_messages_unprocessed")
                .HasFilter("processed_at IS NULL");

            entity.HasIndex(m => new { m.VersionId, m.CreatedAt })
                .HasDatabaseName("ix_outbox_messages_version_created");
        });

        modelBuilder.Entity<ActivePolicyVersionView>(entity =>
        {
            entity.HasNoKey();
            entity.ToView("active_policy_versions");

            entity.Property(v => v.PolicyId).HasColumnName("policy_id");
            entity.Property(v => v.MerchantId).HasColumnName("merchant_id");
            entity.Property(v => v.PolicyType).HasColumnName("policy_type").HasConversion<string>();
            entity.Property(v => v.VersionId).HasColumnName("version_id");
            entity.Property(v => v.VersionNumber).HasColumnName("version_number");
            entity.Property(v => v.ApprovedAt).HasColumnName("approved_at");
            entity.Property(v => v.ApprovedBy).HasColumnName("approved_by");
        });
    }
}
