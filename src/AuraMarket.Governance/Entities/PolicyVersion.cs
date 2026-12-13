using AuraMarket.Contracts;

namespace AuraMarket.Governance.Entities;

/// <summary>
/// Versioned content and approval state for a policy. Optimistically locked via PostgreSQL xmin.
/// </summary>
public sealed class PolicyVersion
{
    public Guid Id { get; set; }
    public Guid PolicyId { get; set; }
    public Policy? Policy { get; set; }
    public int VersionNumber { get; set; }
    public PolicyState State { get; set; }
    public string Content { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public string? LastEditedBy { get; set; }
    public string? SubmittedBy { get; set; }
    public string? ApprovedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>
    /// Populated only upon approval (Task 3) and preserved when activation completes.
    /// </summary>
    public DateTimeOffset? ApprovedAt { get; set; }

    /// <summary>
    /// Populated only when Ingestion activates this version after indexing all chunks.
    /// </summary>
    public DateTimeOffset? ActivatedAt { get; set; }

    /// <summary>
    /// Mapped to PostgreSQL system column xmin for optimistic concurrency.
    /// </summary>
    public uint RowVersion { get; set; }
}
