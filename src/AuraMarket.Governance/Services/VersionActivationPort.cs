using AuraMarket.Contracts;
using AuraMarket.Governance.Abstractions;
using AuraMarket.Governance.Entities;
using AuraMarket.Governance.StateMachine;

namespace AuraMarket.Governance.Services;

/// <summary>
/// Default implementation of <see cref="IVersionActivationPort"/> validating Ingestion-driven
/// state transitions via <see cref="VersionStateMachine"/> and emitting corresponding audit rows.
/// </summary>
public sealed class VersionActivationPort(IClock clock) : IVersionActivationPort
{
    private const string WorkerActor = "system.worker";
    private const string WorkerRole = "System";

    private readonly IClock _clock = clock ?? throw new ArgumentNullException(nameof(clock));

    public PolicyAuditEvent TransitionToSuperseded(
        Guid policyId,
        Guid activeVersionId,
        PolicyState currentState,
        Guid supersedingVersionId,
        string? reason = null)
    {
        VersionStateMachine.EnsureTransition(currentState, PolicyState.Superseded);

        return new PolicyAuditEvent
        {
            Id = Guid.NewGuid(),
            PolicyId = policyId,
            VersionId = activeVersionId,
            Actor = WorkerActor,
            ActorRole = WorkerRole,
            Action = "Superseded",
            FromState = currentState,
            ToState = PolicyState.Superseded,
            Reason = string.IsNullOrWhiteSpace(reason)
                ? $"Superseded by version {supersedingVersionId}"
                : reason.Trim(),
            CreatedAt = _clock.UtcNow
        };
    }

    public PolicyAuditEvent TransitionToActive(
        Guid policyId,
        Guid versionId,
        PolicyState currentState,
        string? reason = null)
    {
        VersionStateMachine.EnsureTransition(currentState, PolicyState.Active);

        return new PolicyAuditEvent
        {
            Id = Guid.NewGuid(),
            PolicyId = policyId,
            VersionId = versionId,
            Actor = WorkerActor,
            ActorRole = WorkerRole,
            Action = "Activated",
            FromState = currentState,
            ToState = PolicyState.Active,
            Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(),
            CreatedAt = _clock.UtcNow
        };
    }

    public PolicyAuditEvent TransitionToIndexingFailed(
        Guid policyId,
        Guid versionId,
        PolicyState currentState,
        string reason)
    {
        VersionStateMachine.EnsureTransition(currentState, PolicyState.IndexingFailed);

        return new PolicyAuditEvent
        {
            Id = Guid.NewGuid(),
            PolicyId = policyId,
            VersionId = versionId,
            Actor = WorkerActor,
            ActorRole = WorkerRole,
            Action = "IndexingFailed",
            FromState = currentState,
            ToState = PolicyState.IndexingFailed,
            Reason = string.IsNullOrWhiteSpace(reason) ? "Indexing failed" : reason.Trim(),
            CreatedAt = _clock.UtcNow
        };
    }
}
